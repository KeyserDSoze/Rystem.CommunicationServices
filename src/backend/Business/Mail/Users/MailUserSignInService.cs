using System.Net;
using System.Security.Cryptography;
using System.Text;
using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Domains.Mail.Authentication;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;

namespace Rystem.CommunicationServices.Business.Mail.Users;

public enum SignInStatus { Success, Failed, Throttled, Unavailable, NotLinked }

/// <param name="Session">The token of the new session, given only to the browser.</param>
/// <param name="Subject">The identity that is not linked yet, for the user to give their administrator.</param>
public sealed record SignInResult(SignInStatus Status, string? Session = null, string? Subject = null)
{
    public override string ToString() => "SignInResult " + Status;
}

/// <param name="State">Also kept in the browser, so that only the browser that started can finish.</param>
public sealed record SignInStart(SignInStatus Status, string? Url = null, string? State = null);

/// <summary>Signs mail users in to their settings page with a one-time code or with their organization's identity
/// provider (authorization code with PKCE, public client). Attempts are throttled like mail sign-ins, apart from
/// them.</summary>
public sealed class MailUserSignInService(IMailUserStore store, IIdentityProviderClient providers)
{
    private const string Kind = "web";
    private const int TokenBytes = 32, MaximumCode = 4096;

    public async Task<IReadOnlyList<MailUserProvider>> ProvidersAsync(string address, CancellationToken ct) =>
        RecipientAddress.TryParse(address) is { } parsed
            ? (await store.ProvidersAsync(parsed.Domain, ct)).Where(x => x.Rules.ClientId is not null).ToArray() : [];

    public async Task<SignInResult> RedeemInvitationAsync(string address, string code, IPAddress source, CancellationToken ct)
    {
        var account = RecipientAddress.TryParse(address)?.Value;
        var keys = Keys(account ?? address, source);
        if (!await store.ReserveAsync(keys, ct)) return new(SignInStatus.Throttled);
        if (account is null || UserInvitation.Digest(code) is not { } digest) return new(SignInStatus.Failed);
        var (token, session) = NewToken();
        var judged = false;
        try
        {
            var accepted = await store.RedeemInvitationAsync(account, digest, session, ct);
            judged = true;
            if (!accepted) return new(SignInStatus.Failed);
            await store.SucceededAsync(keys, ct);
            return new(SignInStatus.Success, token);
        }
        finally
        {
            if (!judged) await store.RefundAsync(keys, CancellationToken.None);
        }
    }

    public async Task<SignInStart> StartAsync(string address, Guid providerId, IPAddress source, string redirectUri,
        CancellationToken ct)
    {
        if (RecipientAddress.TryParse(address) is not { } account) return new(SignInStatus.Failed);
        if (!await store.ReserveAsync(Keys(account.Value, source), ct)) return new(SignInStatus.Throttled);
        var provider = (await ProvidersAsync(account.Value, ct)).FirstOrDefault(x => x.Rules.ProviderId == providerId);
        if (provider is null) return new(SignInStatus.Failed);
        if (await providers.DiscoverAsync(provider.Rules.Issuer, ct) is not { } metadata) return new(SignInStatus.Unavailable);
        var (state, nonce, verifier) = (Random(), Random(), Random());
        await store.SaveAttemptAsync(Digest(state),
            new(provider.Rules.TenantId, providerId, account.Value, nonce, verifier), ct);
        var query = new (string Name, string Value)[]
        {
            ("response_type", "code"), ("client_id", provider.Rules.ClientId!), ("redirect_uri", redirectUri),
            ("scope", "openid email profile"), ("state", state), ("nonce", nonce), ("code_challenge_method", "S256"),
            ("code_challenge", Base64Url(Digest(verifier))), ("login_hint", account.Value)
        };
        var separator = metadata.AuthorizationEndpoint.Contains('?') ? "&" : "?";
        return new(SignInStatus.Success, metadata.AuthorizationEndpoint + separator +
            string.Join('&', query.Select(x => x.Name + "=" + Uri.EscapeDataString(x.Value))), state);
    }

    /// <summary>What the provider sent back. The state has to be the one this browser holds.</summary>
    public async Task<SignInResult> CompleteAsync(string? state, string? browserState, string? code, string? issuer,
        IPAddress source, string redirectUri, CancellationToken ct)
    {
        var failed = new SignInResult(SignInStatus.Failed);
        if (state is not { Length: > 0 and <= 100 } || browserState is null ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(state), Encoding.UTF8.GetBytes(browserState)))
            return failed;
        if (await store.TakeAttemptAsync(Digest(state), ct) is not { } attempt) return failed;
        if (code is not { Length: > 0 and <= MaximumCode }) return failed;
        var provider = (await ProvidersAsync(attempt.Address, ct)).FirstOrDefault(x =>
            x.Rules.ProviderId == attempt.ProviderId && x.Rules.TenantId == attempt.TenantId);
        // RFC 9207: an answer naming another issuer is not this provider's.
        if (provider is null || issuer is not null && issuer != provider.Rules.Issuer) return failed;
        var token = await providers.RedeemCodeAsync(provider.Rules.Issuer, provider.Rules.ClientId!, code, attempt.Verifier,
            redirectUri, ct);
        if (token is null) return failed;
        var result = await providers.ValidateIdTokenAsync(provider.Rules, token, attempt.Nonce, ct);
        if (result.Outcome == TokenOutcome.Unavailable) return new(SignInStatus.Unavailable);
        if (result.Identity is not { } identity) return failed;

        var (session, digest) = NewToken();
        var opened = await store.OpenSessionAsync(attempt.Address, attempt.ProviderId, identity.Subject, digest, ct);
        if (!opened && provider.LinkByEmail && identity.EmailVerified &&
            RecipientAddress.TryParse(identity.Email)?.Value == attempt.Address)
            opened = await store.LinkByEmailAsync(attempt.Address, attempt.ProviderId, identity.Subject, provider.Rules.Issuer,
                digest, ct);
        if (!opened) return new(SignInStatus.NotLinked, Subject: identity.Subject);
        await store.SucceededAsync(Keys(attempt.Address, source), ct);
        return new(SignInStatus.Success, session);
    }

    /// <summary>The digest a session is stored under, or null for anything that is no token.</summary>
    public static byte[]? SessionDigest(string? token) => token is { Length: 43 } ? Digest(token) : null;

    /// <summary>Bound to the session: another site cannot read it and it needs no storage.</summary>
    public static string CsrfToken(string token) =>
        Base64Url(HMACSHA256.HashData(Encoding.ASCII.GetBytes(token), "csrf"u8));

    // The account is counted for each place apart: naming it from many places must not keep its owner out. Nothing
    // here can be guessed, as codes have 160 bits and a provider sign-in has no secret to type.
    private static ThrottleKeys Keys(string account, IPAddress source)
    {
        var keys = ThrottleKeys.For(account, source, Kind);
        return keys with { Account = SHA256.HashData(keys.Pair) };
    }

    private static (string Token, byte[] Digest) NewToken()
    {
        var token = Random();
        return (token, Digest(token));
    }

    private static byte[] Digest(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
    private static string Random() => Base64Url(RandomNumberGenerator.GetBytes(TokenBytes));
    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
