using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Business.Marketplace;
using Rystem.CommunicationServices.Infrastructures.Mail.Identity;

namespace Rystem.CommunicationServices.Infrastructures.Marketplace;

/// <summary>The handler every call to Microsoft Entra ID goes through.</summary>
public sealed record EntraBackchannel(HttpMessageHandler Handler);

/// <param name="IssuerTemplate">The issuer of a tenant, with {tenantid} where its ID goes.</param>
public sealed record EntraSettings(string ClientId, string? ClientSecret, string AuthorizationEndpoint,
    string TokenEndpoint, string IssuerTemplate)
{
    public override string ToString() => "EntraSettings [redacted]";
}

/// <summary>A multi-tenant application: authorization code with PKCE at the shared endpoints, then the ID token checked
/// against the keys and the issuer of the tenant it names (013-AC-07).</summary>
public sealed class EntraClient(EntraSettings settings, OidcProviderClient provider) : IEntraClient, IDisposable
{
    public string AuthorizationUrl(string state, string nonce, string challenge, string redirectUri)
    {
        var query = new (string Name, string Value)[]
        {
            ("response_type", "code"), ("client_id", settings.ClientId), ("redirect_uri", redirectUri),
            ("response_mode", "query"), ("scope", "openid profile"), ("state", state), ("nonce", nonce),
            ("code_challenge_method", "S256"), ("code_challenge", challenge), ("prompt", "select_account")
        };
        return settings.AuthorizationEndpoint + (settings.AuthorizationEndpoint.Contains('?') ? "&" : "?") +
            string.Join('&', query.Select(x => x.Name + "=" + Uri.EscapeDataString(x.Value)));
    }

    public async Task<EntraIdentity?> RedeemAsync(string code, string verifier, string nonce, string redirectUri,
        CancellationToken ct)
    {
        if (await provider.RedeemAtAsync(settings.TokenEndpoint, settings.ClientId, settings.ClientSecret, code, verifier,
                redirectUri, ct) is not { } token || Read(token) is not { } claimed || Id(claimed, "tid") is not { } directory)
            return null;
        // The tenant named by the token only chooses whose issuer and keys it must then satisfy.
        var issuer = settings.IssuerTemplate.Replace("{tenantid}", directory.ToString("D"), StringComparison.Ordinal);
        var rules = new TokenProvider(Guid.Empty, Guid.Empty, issuer, settings.ClientId, [settings.ClientId], null, ["RS256"]);
        if ((await provider.ValidateIdTokenAsync(rules, token, nonce, ct)).Outcome != TokenOutcome.Valid ||
            Id(claimed, "oid") is not { } person)
            return null;
        return new(directory, person, Methods(claimed).Contains("mfa", StringComparer.Ordinal));
    }

    private static JsonWebToken? Read(string token)
    {
        try { return new(token); }
        catch (Exception ex) when (ex is ArgumentException or Microsoft.IdentityModel.Tokens.SecurityTokenException or JsonException)
        { return null; }
    }

    private static Guid? Id(JsonWebToken token, string claim) =>
        token.TryGetPayloadValue<object>(claim, out var value) && value is string text &&
        Guid.TryParseExact(text, "D", out var id) && id != Guid.Empty ? id : null;

    private static IEnumerable<string> Methods(JsonWebToken token) =>
        !token.TryGetPayloadValue<object>("amr", out var value) ? [] : value switch
        {
            JsonElement { ValueKind: JsonValueKind.Array } list => list.EnumerateArray().Select(x => x.ToString()),
            IEnumerable<object> list => list.Select(x => x.ToString() ?? ""),
            _ => []
        };

    public void Dispose() => provider.Dispose();
}
