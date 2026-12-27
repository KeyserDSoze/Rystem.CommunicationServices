using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Authentication;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Business.Mail.Mailboxes;

/// <summary>Administration of mailboxes, aliases and receiving domains (008). Every call is one organization's, made
/// by an authenticated administrator; none returns message content, subjects or addresses of senders.</summary>
public enum MailOutcome
{
    Success, Forbidden, NotFound, Invalid, AddressInvalid, AlreadyExists, AddressReserved, VersionConflict,
    LimitReached, DomainUnavailable, PostmasterRequired, MailboxInUse, Held, MxNotReady, Unavailable,
    UserWithoutMailbox, NoticeUnavailable, ServiceArchived
}

public enum InboundState { Disabled, PendingMx, Active }

/// <param name="Verified">Ownership is currently proven.</param>
public sealed record MailDomainView(Guid DomainId, string Name, bool Verified, InboundState State,
    Guid? PostmasterMailboxId, Guid? CatchAllMailboxId, DateTimeOffset? MxCheckedAt, Guid ServiceId = default);

public enum MailboxKind { User = 1, Shared = 2 }

public sealed record MailboxView(Guid Id, MailboxKind Kind, string Address, string DisplayName, Guid? OwnerPrincipalId,
    bool Enabled, bool Hold, long UsedBytes, long QuotaBytes, long Messages, long QuotaMessages, int? RetentionDays,
    Guid ServiceId = default);

public sealed record MailGrantView(Guid PrincipalId, bool Read, bool Write, bool SendAs);

public sealed record FolderCount(string Folder, long Messages, long Unread);

/// <summary>What arrived, without content or addresses.</summary>
public sealed record ReceivedEntry(DateTimeOffset ReceivedAt, long Size, bool Junk, string Spf, string Dkim, string Dmarc,
    bool Scanned);

public sealed record MailboxDetail(MailboxView Mailbox, IReadOnlyList<MailGrantView> Grants,
    IReadOnlyList<FolderCount> Folders, IReadOnlyList<ReceivedEntry> Recent);

public sealed record MailAliasView(Guid Id, string Address, bool Enabled, IReadOnlyList<Guid> MailboxIds,
    Guid ServiceId = default);

public sealed record MailPrincipalView(Guid Id, string Login, string DisplayName, bool Enabled);

public sealed record MailSettingsView(bool MalwareScanRequired, int MaxMessageBytes, bool DmarcRejectToJunk,
    IReadOnlyList<string> AllowedSenders, IReadOnlyList<string> BlockedSenders, long DefaultQuotaBytes,
    long DefaultQuotaMessages, int TrashJunkDays, int? RetentionDays, int AcceptPerMinute, long Version);

public sealed record NewMailbox(Guid DomainId, string? LocalPart, MailboxKind Kind, string? DisplayName,
    Guid? OwnerPrincipalId, long? QuotaBytes, bool ReuseDeletedAddress);

public sealed record MailboxChanges(string? DisplayName, bool Enabled, bool Hold, long QuotaBytes, long QuotaMessages,
    int? RetentionDays, Guid? OwnerPrincipalId);

public sealed record NewAlias(Guid DomainId, string? LocalPart, IReadOnlyList<Guid> MailboxIds, bool ReuseDeletedAddress);

/// <summary>An app password without anything that could be used as one.</summary>
public sealed record MailAppPasswordView(Guid Id, string Name, IReadOnlyList<string> Scopes, DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt, DateTimeOffset? RevokedAt, DateTimeOffset? LastUsedAt, string? LastUsedProtocol);

public interface IMailDirectory
{
    Task<(MailOutcome Outcome, IReadOnlyList<MailAppPasswordView> Passwords)> ListAppPasswordsAsync(MembershipActor actor,
        Guid principalId, CancellationToken ct);
    /// <summary>Returns the password once; only its digest is kept (009-FR-002).</summary>
    Task<(MailOutcome Outcome, Guid Id, string? Password)> CreateAppPasswordAsync(MembershipActor actor, Guid principalId,
        string? name, MailScopes scopes, int? expiresInDays, CancellationToken ct);
    Task<MailOutcome> RevokeAppPasswordAsync(MembershipActor actor, Guid id, CancellationToken ct);
    Task<(MailOutcome Outcome, IReadOnlyList<MailDomainView> Domains)> ListDomainsAsync(MembershipActor actor, CancellationToken ct,
        Guid? serviceId = null);
    /// <summary>Waiting for the MX record: nothing is received yet.</summary>
    Task<MailOutcome> EnableDomainAsync(MembershipActor actor, Guid domainId, Guid postmasterMailboxId, CancellationToken ct);
    /// <summary>Records an MX check; only a passing one makes the domain active.</summary>
    Task<MailOutcome> RecordMxCheckAsync(MembershipActor actor, Guid domainId, bool points, CancellationToken ct);
    Task<MailOutcome> DisableDomainAsync(MembershipActor actor, Guid domainId, CancellationToken ct);
    Task<MailOutcome> SetCatchAllAsync(MembershipActor actor, Guid domainId, Guid? mailboxId, CancellationToken ct);
    Task<(MailOutcome Outcome, IReadOnlyList<MailboxView> Mailboxes)> ListMailboxesAsync(MembershipActor actor, CancellationToken ct,
        Guid? serviceId = null);
    Task<(MailOutcome Outcome, MailboxDetail? Detail)> ReadMailboxAsync(MembershipActor actor, Guid id, CancellationToken ct);
    Task<(MailOutcome Outcome, Guid Id)> CreateMailboxAsync(MembershipActor actor, NewMailbox mailbox, CancellationToken ct);
    Task<MailOutcome> UpdateMailboxAsync(MembershipActor actor, Guid id, MailboxChanges changes, CancellationToken ct);
    /// <summary>Releases the address and keeps the content for 30 days.</summary>
    Task<MailOutcome> DeleteMailboxAsync(MembershipActor actor, Guid id, CancellationToken ct);
    /// <summary>No right removes the grant.</summary>
    Task<MailOutcome> SetGrantAsync(MembershipActor actor, Guid mailboxId, Guid principalId, MailRights rights, CancellationToken ct);
    Task<(MailOutcome Outcome, IReadOnlyList<MailAliasView> Aliases)> ListAliasesAsync(MembershipActor actor, CancellationToken ct,
        Guid? serviceId = null);
    Task<(MailOutcome Outcome, Guid Id)> CreateAliasAsync(MembershipActor actor, NewAlias alias, CancellationToken ct);
    Task<MailOutcome> UpdateAliasAsync(MembershipActor actor, Guid id, bool enabled, IReadOnlyList<Guid> mailboxIds, CancellationToken ct);
    Task<MailOutcome> DeleteAliasAsync(MembershipActor actor, Guid id, CancellationToken ct);
    Task<(MailOutcome Outcome, IReadOnlyList<MailPrincipalView> Principals)> ListPrincipalsAsync(MembershipActor actor, CancellationToken ct);
    Task<(MailOutcome Outcome, Guid Id)> CreatePrincipalAsync(MembershipActor actor, string? login, string? displayName, CancellationToken ct);
    Task<MailOutcome> UpdatePrincipalAsync(MembershipActor actor, Guid id, string? displayName, bool enabled, CancellationToken ct);
    Task<(MailOutcome Outcome, MailSettingsView? Settings)> ReadSettingsAsync(MembershipActor actor, CancellationToken ct);
    Task<MailOutcome> SaveSettingsAsync(MembershipActor actor, MailSettingsView settings, CancellationToken ct);
}

/// <summary>Turns receiving on for a domain only once its MX points to this platform and nowhere else (008-FR-009).</summary>
public sealed class MailDomainActivation(IMailDirectory directory, IDnsLookup lookup, MailHostSettings settings)
{
    public async Task<MailOutcome> CheckAsync(MembershipActor actor, Guid domainId, CancellationToken ct)
    {
        if (settings.MxHostName is not { } host) return MailOutcome.Unavailable;
        var (outcome, domains) = await directory.ListDomainsAsync(actor, ct);
        if (outcome != MailOutcome.Success) return outcome;
        if (domains.FirstOrDefault(x => x.DomainId == domainId) is not { } domain) return MailOutcome.NotFound;
        if (domain.State == InboundState.Disabled) return MailOutcome.Invalid;
        var answer = await lookup.LookupAsync(domain.Name, DnsRecordType.Mx, ct);
        if (answer.Status == DnsLookupStatus.Unavailable) return MailOutcome.Unavailable;
        var points = answer.Status == DnsLookupStatus.Ok && answer.Answers.Count > 0 &&
            answer.Answers.All(x => string.Equals(x.Value.TrimEnd('.'), host, StringComparison.OrdinalIgnoreCase));
        var recorded = await directory.RecordMxCheckAsync(actor, domainId, points, ct);
        return recorded != MailOutcome.Success ? recorded : points ? MailOutcome.Success : MailOutcome.MxNotReady;
    }
}

/// <param name="MxHostName">MailPlatform:MxHostName, the name of the inbound mail server; null when not set.</param>
public sealed record MailHostSettings(string? MxHostName);

/// <summary>What a mail program is told to connect to; null while the operator has not set the name.</summary>
public sealed record MailClientHosts(string? ImapHostName, string? SubmissionHostName);
