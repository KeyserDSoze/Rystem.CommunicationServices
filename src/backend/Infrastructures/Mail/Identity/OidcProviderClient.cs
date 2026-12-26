using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Domains.Mail.Authentication;

namespace Rystem.CommunicationServices.Infrastructures.Mail.Identity;

/// <summary>Reads organizations' identity providers and checks what they sign (009-FR-004, FR-006). Only HTTPS, only
/// public addresses unless the operator names the host, no redirects, bounded answers and cached keys, refreshed for
/// an unknown key id at most every five minutes.</summary>
public sealed class OidcProviderClient(HttpMessageHandler handler, TimeProvider clock,
    IReadOnlyCollection<string>? allowedHosts = null, bool allowLoopbackHttp = false) : IIdentityProviderClient, IDisposable
{
    public const int MaximumTokenBytes = 8192, MaximumResponseBytes = 256 * 1024;
    private const int MaximumProviders = 1000, MaximumKeys = 30;
    private static readonly TimeSpan Fresh = TimeSpan.FromHours(1), UnknownKeyRefresh = TimeSpan.FromMinutes(5),
        FailureRetry = TimeSpan.FromSeconds(30), Skew = TimeSpan.FromSeconds(60);
    private static readonly JsonWebTokenHandler Tokens = new() { MaximumTokenSizeInBytes = MaximumTokenBytes };

    private readonly HttpClient http = new(handler, disposeHandler: false)
    {
        Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = MaximumResponseBytes
    };
    private readonly ConcurrentDictionary<string, Cached> cache = new(StringComparer.Ordinal);

    private sealed record Document(OidcMetadata Metadata, IReadOnlyList<SecurityKey> Keys);

    private sealed class Cached
    {
        public readonly SemaphoreSlim Gate = new(1);
        public Document? Document;
        public DateTimeOffset Read, Attempted = DateTimeOffset.MinValue;
    }

    /// <summary>A client whose connections go only to public addresses, or to the hosts the operator allows.</summary>
    public static OidcProviderClient Create(IHostResolver resolver, IReadOnlyCollection<string> allowedPrivateHosts,
        TimeProvider clock) => new(Handler(resolver, allowedPrivateHosts), clock, allowedPrivateHosts);

    public static HttpMessageHandler Handler(IHostResolver resolver, IReadOnlyCollection<string> allowedPrivateHosts)
    {
        var connector = new SafeSocketConnector(resolver);
        var allowed = new HashSet<string>(allowedPrivateHosts, StringComparer.OrdinalIgnoreCase);
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            // The addresses are checked and then connected to, so a name cannot change in between.
            ConnectCallback = async (context, ct) =>
            {
                var host = context.DnsEndPoint.Host;
                var socket = await connector.ConnectAsync(host, context.DnsEndPoint.Port, allowed.Contains(host), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
        };
    }

    public async Task<OidcMetadata?> DiscoverAsync(string issuer, CancellationToken ct) =>
        (await ReadAsync(issuer, null, ct))?.Metadata;

    public async Task<string?> RedeemCodeAsync(string issuer, string clientId, string code, string verifier,
        string redirectUri, CancellationToken ct)
    {
        if (await DiscoverAsync(issuer, ct) is not { } metadata) return null;
        return await RedeemAtAsync(metadata.TokenEndpoint, clientId, null, code, verifier, redirectUri, ct);
    }

    /// <summary>The same exchange at a token endpoint the operator configured, shared by several issuers.</summary>
    public async Task<string?> RedeemAtAsync(string tokenEndpoint, string clientId, string? clientSecret, string code,
        string verifier, string redirectUri, CancellationToken ct)
    {
        if (Allowed(tokenEndpoint) is not { } endpoint) return null;
        try
        {
            var form = new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code", ["client_id"] = clientId, ["code"] = code,
                ["code_verifier"] = verifier, ["redirect_uri"] = redirectUri
            };
            if (clientSecret is not null) form["client_secret"] = clientSecret;
            using var response = await http.PostAsync(endpoint, new FormUrlEncodedContent(form), ct);
            if (!response.IsSuccessStatusCode) return null;
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            return Text(document.RootElement, "id_token") is { Length: <= MaximumTokenBytes } token ? token : null;
        }
        catch (Exception ex) when (Unreachable(ex, ct)) { return null; }
    }

    public string? ClaimedIssuer(string token)
    {
        if (token.Length is 0 or > MaximumTokenBytes || !Tokens.CanReadToken(token)) return null;
        try { return new JsonWebToken(token).Issuer; }
        catch (Exception ex) when (ex is ArgumentException or SecurityTokenException or JsonException) { return null; }
    }

    public Task<TokenResult> ValidateAccessTokenAsync(TokenProvider provider, string token, CancellationToken ct)
    {
        // Without a required scope, the page's own ID token must not pass for a mail program's.
        var audiences = provider.RequiredScope is null
            ? provider.Audiences.Where(x => x != provider.ClientId).ToArray() : provider.Audiences;
        return audiences.Count == 0 ? Task.FromResult(new TokenResult(TokenOutcome.Invalid))
            : ValidateAsync(provider, token, audiences, jwt => HasScope(jwt, provider.RequiredScope), ct);
    }

    public Task<TokenResult> ValidateIdTokenAsync(TokenProvider provider, string token, string nonce, CancellationToken ct) =>
        provider.ClientId is not { } client ? Task.FromResult(new TokenResult(TokenOutcome.Invalid))
            : ValidateAsync(provider, token, [client], jwt =>
                jwt.TryGetPayloadValue<string>("nonce", out var sent) && sent == nonce &&
                (jwt.TryGetPayloadValue<string>("azp", out var party) ? party == client : jwt.Audiences.Count() == 1), ct);

    private async Task<TokenResult> ValidateAsync(TokenProvider provider, string token, IReadOnlyList<string> audiences,
        Func<JsonWebToken, bool> accepted, CancellationToken ct)
    {
        var invalid = new TokenResult(TokenOutcome.Invalid);
        if (token.Length is 0 or > MaximumTokenBytes || !Tokens.CanReadToken(token)) return invalid;
        JsonWebToken jwt;
        try { jwt = new(token); }
        catch (Exception ex) when (ex is ArgumentException or SecurityTokenException or JsonException) { return invalid; }
        var algorithm = jwt.Alg;
        if (!provider.Algorithms.Contains(algorithm) || !IdentityProviderSettings.SupportedAlgorithms.Contains(algorithm))
            return invalid;
        var kid = string.IsNullOrEmpty(jwt.Kid) ? null : jwt.Kid;
        if (await ReadAsync(provider.Issuer, kid, ct) is not { } document) return new(TokenOutcome.Unavailable);
        var keys = document.Keys.Where(x => kid is null || x.KeyId == kid).ToArray();
        if (keys.Length == 0) return invalid;
        var now = clock.GetUtcNow().UtcDateTime;
        var result = await Tokens.ValidateTokenAsync(jwt, new TokenValidationParameters
        {
            IssuerValidator = (issuer, _, _) => issuer == provider.Issuer ? issuer
                : throw new SecurityTokenInvalidIssuerException("Unexpected issuer."),
            ValidAudiences = audiences, IgnoreTrailingSlashWhenValidatingAudience = false,
            ValidAlgorithms = [algorithm], IssuerSigningKeys = keys, TryAllIssuerSigningKeys = true,
            RequireSignedTokens = true, RequireExpirationTime = true, ValidateIssuerSigningKey = true,
            LifetimeValidator = (from, to, _, _) => to is { } end && end > now - Skew && (from is null || from <= now + Skew)
        });
        if (!result.IsValid || !accepted(jwt)) return invalid;
        var subject = jwt.Subject;
        if (subject is not { Length: > 0 and <= 255 } || subject.Any(char.IsControl)) return invalid;
        var email = jwt.TryGetPayloadValue<string>("email", out var claimed) && claimed.Length <= 320 ? claimed : null;
        var verified = jwt.TryGetPayloadValue<object>("email_verified", out var flag) && flag is true or "true";
        return new(TokenOutcome.Valid, new(subject, email, verified, new DateTimeOffset(jwt.ValidTo, TimeSpan.Zero)));
    }

    private static bool HasScope(JsonWebToken jwt, string? required)
    {
        if (required is null) return true;
        foreach (var name in new[] { "scp", "scope" })
        {
            if (!jwt.TryGetPayloadValue<object>(name, out var value)) continue;
            var scopes = value switch
            {
                string text => text.Split(' '),
                JsonElement { ValueKind: JsonValueKind.Array } list => list.EnumerateArray().Select(x => x.ToString()),
                IEnumerable<object> list => list.Select(x => x.ToString() ?? ""),
                _ => []
            };
            if (scopes.Contains(required, StringComparer.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>The cached document of a provider, or null while it cannot be read.</summary>
    private async Task<Document?> ReadAsync(string issuer, string? kid, CancellationToken ct)
    {
        if (cache.Count >= MaximumProviders && !cache.ContainsKey(issuer)) cache.Clear();
        var entry = cache.GetOrAdd(issuer, _ => new Cached());
        await entry.Gate.WaitAsync(ct);
        try
        {
            var now = clock.GetUtcNow();
            var current = entry.Document is not null && now - entry.Read < Fresh;
            if (current && (kid is null || entry.Document!.Keys.Any(x => x.KeyId == kid))) return entry.Document;
            if (now - entry.Attempted < (current ? UnknownKeyRefresh : FailureRetry)) return current ? entry.Document : null;
            entry.Attempted = now;
            // Read to the end whoever asked: a visitor who leaves must not leave the provider marked as failing.
            // The client's own time limits bound it.
            var read = await FetchAsync(issuer, CancellationToken.None);
            if (read is null) return current ? entry.Document : null;
            (entry.Document, entry.Read) = (read, now);
            return read;
        }
        finally { entry.Gate.Release(); }
    }

    private async Task<Document?> FetchAsync(string issuer, CancellationToken ct)
    {
        try
        {
            if (Allowed(issuer.TrimEnd('/') + "/.well-known/openid-configuration") is not { } discovery) return null;
            using var metadata = JsonDocument.Parse(await GetAsync(discovery, ct));
            var root = metadata.RootElement;
            if (Text(root, "issuer") != issuer || Allowed(Text(root, "jwks_uri")) is not { } jwks ||
                Allowed(Text(root, "authorization_endpoint")) is not { } authorization ||
                Allowed(Text(root, "token_endpoint")) is not { } token) return null;
            var set = new JsonWebKeySet(System.Text.Encoding.UTF8.GetString(await GetAsync(jwks, ct)));
            // Signing keys only; a symmetric key published by mistake is not one.
            var keys = set.Keys.Where(x => x.Kty is "RSA" or "EC" && x.Use is null or "" or "sig")
                .Take(MaximumKeys).Cast<SecurityKey>().ToArray();
            return keys.Length == 0 ? null : new(new(authorization.AbsoluteUri, token.AbsoluteUri), keys);
        }
        catch (Exception ex) when (Unreachable(ex, ct)) { return null; }
    }

    private async Task<byte[]> GetAsync(Uri uri, CancellationToken ct)
    {
        using var response = await http.GetAsync(uri, ct);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException("The provider refused.");
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    private Uri? Allowed(string? value) => value is { Length: <= 1000 } && Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.UserInfo.Length == 0 && (uri.Scheme == Uri.UriSchemeHttps &&
        (uri.Port is 443 or 8443 || allowedHosts?.Contains(uri.Host, StringComparer.OrdinalIgnoreCase) == true) ||
        allowLoopbackHttp && uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback) ? uri : null;

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Unreachable(Exception ex, CancellationToken ct) => !ct.IsCancellationRequested &&
        ex is HttpRequestException or IOException or JsonException or ArgumentException or InvalidOperationException
            or OperationCanceledException or DestinationException or SocketException;

    public void Dispose() => http.Dispose();
}
