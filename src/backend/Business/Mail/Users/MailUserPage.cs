using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Domains.Mail.Authentication;

namespace Rystem.CommunicationServices.Business.Mail.Users;

public sealed record MailUserProvider(TokenProvider Rules, string Name, bool LinkByEmail);

/// <summary>A signed-in user of the mail settings page. Tenant and user stay in the database with the session.</summary>
/// <param name="Invited">Signed in with a one-time code rather than with the identity provider.</param>
public sealed record MailUserSession(string Address, string DisplayName, bool Invited, DateTimeOffset Expires)
{
    public override string ToString() => "MailUserSession [redacted]";
}

public sealed record OidcAttempt(Guid TenantId, Guid ProviderId, string Address, string Nonce, string Verifier)
{
    public override string ToString() => "OidcAttempt [redacted]";
}

/// <summary>The mail settings page's data (009-FR-003). Sessions are named by the digest of their token, and every
/// read and change is decided by the database from the session alone.</summary>
public interface IMailUserStore
{
    Task<IReadOnlyList<MailUserProvider>> ProvidersAsync(string domain, CancellationToken ct);
    Task<bool> ReserveAsync(ThrottleKeys keys, CancellationToken ct);
    Task RefundAsync(ThrottleKeys keys, CancellationToken ct);
    Task SucceededAsync(ThrottleKeys keys, CancellationToken ct);
    /// <summary>Spends a one-time code and opens a session.</summary>
    Task<bool> RedeemInvitationAsync(string address, byte[] codeDigest, byte[] sessionDigest, CancellationToken ct);
    Task SaveAttemptAsync(byte[] stateDigest, OidcAttempt attempt, CancellationToken ct);
    /// <summary>An attempt is answered once.</summary>
    Task<OidcAttempt?> TakeAttemptAsync(byte[] stateDigest, CancellationToken ct);
    Task<bool> OpenSessionAsync(string address, Guid providerId, string subject, byte[] sessionDigest, CancellationToken ct);
    /// <summary>Links a verified address on first use, tells the user in their Inbox and opens a session.</summary>
    Task<bool> LinkByEmailAsync(string address, Guid providerId, string subject, string issuer, byte[] sessionDigest,
        CancellationToken ct);
    Task<MailUserSession?> SessionAsync(byte[] sessionDigest, CancellationToken ct);
    Task EndAsync(byte[] sessionDigest, CancellationToken ct);
    Task<IReadOnlyList<MailAppPasswordView>> PasswordsAsync(byte[] sessionDigest, CancellationToken ct);
    Task<(MailOutcome Outcome, Guid Id, string? Password)> CreatePasswordAsync(byte[] sessionDigest, string? name,
        MailScopes scopes, int? expiresInDays, bool invited, CancellationToken ct);
    Task<MailOutcome> RevokePasswordAsync(byte[] sessionDigest, Guid id, CancellationToken ct);
    /// <summary>Whether the domain is a mail domain that mail programs are answered about.</summary>
    Task<bool> DiscoveryAsync(string domain, CancellationToken ct);
}
