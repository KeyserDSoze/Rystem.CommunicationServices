using Rystem.CommunicationServices.Domains.Mail.Mailboxes;

namespace Rystem.CommunicationServices.Business.Mail.Mailboxes;

/// <summary>Built by trusted code after it authenticated the principal. The store checks the principal's rights on
/// the mailbox again inside every transaction (008-FR-023).</summary>
public sealed record MailAccessContext(Guid TenantId, Guid PrincipalId, Guid MailboxId);

[Flags]
public enum MailRights { None = 0, Read = 1, Write = 2, SendAs = 4 }

public sealed record MailFolder(Guid Id, string Name, SpecialUse Special, bool Subscribed);

/// <param name="Recent">The identifiers this opening claimed as recent; empty without a claim.</param>
public sealed record FolderSnapshot(Guid FolderId, long UidValidity, long UidNext, long HighestModSeq, long Messages,
    long Unseen, IReadOnlyList<long> Recent);

public sealed record MailEntry(long Uid, long ModSeq, long Size, DateTimeOffset InternalDate, MessageFlags Flags,
    IReadOnlyList<string> Keywords, DateTimeOffset? SentDate, string? MessageId, string? Subject, string? Sender,
    string? Recipients)
{
    public override string ToString() => $"MailEntry {Uid} [redacted]";
}

/// <param name="HeaderBlock">The top-level header as received, at most 64 KiB.</param>
/// <param name="Structure">The MIME tree as JSON, or null when the message is kept opaque.</param>
public sealed record MailStructure(byte[] HeaderBlock, string? Structure)
{
    public override string ToString() => "MailStructure [redacted]";
}

public sealed record MailAppend(Stream Content, MessageFlags Flags, IReadOnlyList<string> Keywords, DateTimeOffset InternalDate)
{
    public override string ToString() => "MailAppend [redacted]";
}

public sealed record AppendedMessage(long UidValidity, long Uid, long ModSeq);

public enum FlagChange { Add, Remove, Replace }

/// <param name="Modified">Identifiers left alone because they changed after "unchangedSince" (RFC 7162).</param>
public sealed record FlagsResult(IReadOnlyList<MailEntry> Updated, IReadOnlyList<long> Modified);

public sealed record UidMapping(long UidValidity, IReadOnlyList<(long Source, long Target)> Uids);

/// <param name="Changed">Entries added or changed after the given MODSEQ.</param>
/// <param name="Vanished">Identifiers expunged after it.</param>
public sealed record FolderChanges(long HighestModSeq, IReadOnlyList<MailEntry> Changed, IReadOnlyList<long> Vanished);

/// <summary>Every given criterion must match; text is matched without case as a substring.</summary>
public sealed record MailQuery(string? Text = null, string? Subject = null, string? From = null, string? To = null,
    DateTimeOffset? Since = null, DateTimeOffset? Before = null, long? LargerThan = null, long? SmallerThan = null,
    MessageFlags WithFlags = MessageFlags.None, MessageFlags WithoutFlags = MessageFlags.None, string? Keyword = null)
{
    public override string ToString() => "MailQuery [redacted]";
}

public sealed record MailboxQuota(long UsedBytes, long QuotaBytes, long Messages, long QuotaMessages);

public sealed record AccessibleMailbox(Guid MailboxId, string DisplayName, MailRights Rights);

public enum MailStoreFailure
{
    /// <summary>No such mailbox for this principal, or not the right asked: the two are not told apart.</summary>
    Denied = 1,
    NotFound, Invalid, Exists, LimitReached, OverQuota, TooLarge, ScanUnavailable, Infected, ContentUnavailable
}

public sealed class MailStoreException(MailStoreFailure failure) : Exception($"Mailbox operation refused: {failure}.")
{
    public MailStoreFailure Failure { get; } = failure;
}

/// <summary>Who may open which mailbox (consumed by 009 and the mailbox API).</summary>
public interface IMailAccess
{
    Task<IReadOnlyList<AccessibleMailbox>> ListAsync(Guid tenantId, Guid principalId, CancellationToken ct);
}

/// <summary>The mailbox store contract (ADR 0252, owned by 008): IMAP-compatible identifiers. UIDVALIDITY never comes
/// back, UIDs only grow within a folder, and every change carries a MODSEQ of its mailbox.</summary>
public interface IMailboxStore : IMailAccess
{
    Task<IReadOnlyList<MailFolder>> ListFoldersAsync(MailAccessContext context, CancellationToken ct);
    Task<MailFolder> CreateFolderAsync(MailAccessContext context, string name, CancellationToken ct);
    Task RenameFolderAsync(MailAccessContext context, Guid folderId, string name, CancellationToken ct);
    Task DeleteFolderAsync(MailAccessContext context, Guid folderId, CancellationToken ct);
    Task SubscribeAsync(MailAccessContext context, Guid folderId, bool subscribed, CancellationToken ct);
    Task<FolderSnapshot> OpenFolderAsync(MailAccessContext context, Guid folderId, bool claimRecent, CancellationToken ct);
    Task<IReadOnlyList<MailEntry>> ListEntriesAsync(MailAccessContext context, Guid folderId, UidSet? uids,
        long changedSince, int limit, CancellationToken ct);
    Task<MailStructure> GetStructureAsync(MailAccessContext context, Guid folderId, long uid, CancellationToken ct);
    Task<Stream> OpenContentAsync(MailAccessContext context, Guid folderId, long uid, long offset, CancellationToken ct);
    Task<AppendedMessage> AppendAsync(MailAccessContext context, Guid folderId, MailAppend message, CancellationToken ct);
    Task<FlagsResult> SetFlagsAsync(MailAccessContext context, Guid folderId, UidSet uids, FlagChange change,
        MessageFlags flags, IReadOnlyList<string> keywords, long? unchangedSince, CancellationToken ct);
    Task<UidMapping> CopyAsync(MailAccessContext context, Guid folderId, UidSet uids, Guid targetFolderId, CancellationToken ct);
    Task<UidMapping> MoveAsync(MailAccessContext context, Guid folderId, UidSet uids, Guid targetFolderId, CancellationToken ct);
    /// <summary>Removes the entries flagged \Deleted, of all or of the given identifiers.</summary>
    Task<IReadOnlyList<long>> ExpungeAsync(MailAccessContext context, Guid folderId, UidSet? uids, CancellationToken ct);
    Task<IReadOnlyList<long>> SearchAsync(MailAccessContext context, Guid folderId, MailQuery query, CancellationToken ct);
    Task<FolderChanges> ChangesSinceAsync(MailAccessContext context, Guid folderId, long modSeq, CancellationToken ct);
    Task<MailboxQuota> GetQuotaAsync(MailAccessContext context, CancellationToken ct);
}

/// <summary>Change notification: LISTEN/NOTIFY with polling as the fallback. Only MODSEQ values travel.</summary>
public interface IMailboxChangeFeed
{
    /// <summary>Returns the mailbox MODSEQ as soon as it is above the known one, or after the timeout.</summary>
    Task<long> WaitForChangeAsync(MailAccessContext context, long knownModSeq, TimeSpan timeout, CancellationToken ct);
}
