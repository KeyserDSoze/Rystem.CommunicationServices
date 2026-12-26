namespace Rystem.CommunicationServices.Business.Mail.Authentication;

/// <summary>What a token must match to sign somebody of one organization in (009-FR-004).</summary>
public sealed record TokenProvider(Guid TenantId, Guid ProviderId, string Issuer, string? ClientId,
    IReadOnlyList<string> Audiences, string? RequiredScope, IReadOnlyList<string> Algorithms);

/// <summary>Who a validated token names. The email claim links nobody unless the provider verified it.</summary>
public sealed record TokenIdentity(string Subject, string? Email, bool EmailVerified, DateTimeOffset Expires)
{
    public override string ToString() => "TokenIdentity [redacted]";
}

public enum TokenOutcome { Valid, Invalid, Unavailable }

public sealed record TokenResult(TokenOutcome Outcome, TokenIdentity? Identity = null);

public interface ITenantTokenValidator
{
    /// <summary>The issuer a token claims, only to choose whose rules to check it against.</summary>
    string? ClaimedIssuer(string token);

    /// <summary>An access token a mail program presents (OAUTHBEARER, XOAUTH2).</summary>
    Task<TokenResult> ValidateAccessTokenAsync(TokenProvider provider, string token, CancellationToken ct);
}

/// <summary>Where a provider's sign-in happens.</summary>
public sealed record OidcMetadata(string AuthorizationEndpoint, string TokenEndpoint);

/// <summary>An organization's identity provider as a web sign-in uses it.</summary>
public interface IIdentityProviderClient : ITenantTokenValidator
{
    Task<OidcMetadata?> DiscoverAsync(string issuer, CancellationToken ct);

    /// <summary>Exchanges an authorization code, with its PKCE verifier, for an ID token; null when refused.</summary>
    Task<string?> RedeemCodeAsync(string issuer, string clientId, string code, string verifier, string redirectUri,
        CancellationToken ct);

    /// <summary>The ID token of a web sign-in: for this application and for this attempt.</summary>
    Task<TokenResult> ValidateIdTokenAsync(TokenProvider provider, string token, string nonce, CancellationToken ct);
}
