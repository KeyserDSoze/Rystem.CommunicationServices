using Rystem.CommunicationServices.Domains.Mail.Mailboxes;

namespace Rystem.CommunicationServices.Domains.Mail.Imap;

public enum ImapVerb
{
    Capability, Noop, Logout, Id, Authenticate, Login, Select, Examine, Create, Delete, Rename, Subscribe, Unsubscribe,
    List, Lsub, Status, Append, Check, Close, Expunge, Search, Fetch, Store, Copy, Move, Idle, Namespace, Unselect,
    GetQuota, GetQuotaRoot, SetQuota
}

[Flags]
public enum ImapStatusItems
{
    None = 0, Messages = 1, Recent = 2, UidNext = 4, UidValidity = 8, Unseen = 16, Deleted = 32, DeletedStorage = 64,
    AppendLimit = 128
}

public enum ImapFetchKind
{
    Envelope, Flags, InternalDate, Rfc822, Rfc822Header, Rfc822Size, Rfc822Text, Body, BodyStructure, Uid, Section
}

public enum ImapSectionText { None, Header, HeaderFields, HeaderFieldsNot, Text, Mime }

/// <summary>One thing asked of a message. A section is "BODY[part.text]" with an optional byte range.</summary>
public sealed record ImapFetchItem(ImapFetchKind Kind)
{
    public bool Peek { get; init; }
    public IReadOnlyList<int> Part { get; init; } = [];
    public ImapSectionText Text { get; init; }
    public IReadOnlyList<string> Fields { get; init; } = [];
    public long? Offset { get; init; }
    public long? Count { get; init; }
}

public enum ImapSearchOp
{
    And, Or, Not, All, Answered, Bcc, Before, Body, Cc, Deleted, Draft, Flagged, From, Header, Keyword, Larger, New, Old,
    On, Recent, Seen, SentBefore, SentOn, SentSince, Since, Smaller, Subject, Text, To, Uid, Unanswered, Undeleted,
    Undraft, Unflagged, Unkeyword, Unseen, Sequence
}

public sealed record ImapSearchKey(ImapSearchOp Op)
{
    public IReadOnlyList<ImapSearchKey> Keys { get; init; } = [];
    /// <summary>The string searched for, the keyword or the header value.</summary>
    public string Value { get; init; } = "";
    public string Field { get; init; } = "";
    public DateOnly Date { get; init; }
    public long Number { get; init; }
    public UidSet? Set { get; init; }
    public override string ToString() => $"ImapSearchKey {Op} [redacted]";
}

public enum ImapStoreMode { Replace, Add, Remove }

public sealed record ImapStore(ImapStoreMode Mode, bool Silent, MessageFlags Flags, IReadOnlyList<string> Keywords);

/// <summary>The arguments of APPEND that come before the message itself.</summary>
public sealed record ImapAppend(MessageFlags Flags, IReadOnlyList<string> Keywords, DateTimeOffset? InternalDate);

/// <summary>A parsed command. Mailbox names are already decoded from modified UTF-7.</summary>
public sealed record ImapCommand(ImapVerb Verb)
{
    public bool Uid { get; init; }
    public string Mailbox { get; init; } = "";
    /// <summary>The new name of RENAME, the target of COPY and MOVE is <see cref="Mailbox"/>, the pattern of LIST.</summary>
    public string Argument { get; init; } = "";
    public string User { get; init; } = "";
    public string Secret { get; init; } = "";
    public string? InitialResponse { get; init; }
    /// <summary>LIST (SPECIAL-USE): only folders with a special use.</summary>
    public bool SpecialUseOnly { get; init; }
    public UidSet? Set { get; init; }
    public IReadOnlyList<ImapFetchItem> Fetch { get; init; } = [];
    public ImapStore? Store { get; init; }
    public ImapSearchKey? Search { get; init; }
    public ImapStatusItems Status { get; init; }
    public ImapAppend? Append { get; init; }

    /// <summary>Arguments can be credentials, addresses or content.</summary>
    public override string ToString() => $"ImapCommand {Verb} [redacted]";
}
