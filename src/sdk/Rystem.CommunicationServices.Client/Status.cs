namespace Rystem.CommunicationServices.Client;

/// <summary>Where a message is in the service. Values a newer service adds are <see cref="Unknown"/>.</summary>
public enum MessageState
{
    /// <summary>A state this version does not know; see the raw value.</summary>
    Unknown,
    /// <summary>Waiting to be handed over, possibly after a temporary failure.</summary>
    Pending,
    /// <summary>Taken by a worker.</summary>
    Leased,
    /// <summary>Being handed to the transport.</summary>
    HandingOff,
    /// <summary>The next SMTP hop accepted it for at least one recipient. It does not mean it was delivered.</summary>
    AcceptedByTransport,
    /// <summary>Not sent; see the failure.</summary>
    Failed,
    /// <summary>The connection was lost during the handoff: it may have been delivered and is never sent again by the
    /// service. Sending it again with a new idempotency key may deliver it twice; the client never does that.</summary>
    Uncertain
}

/// <summary>Why a message ended without being accepted by the transport.</summary>
public enum MessageFailure
{
    /// <summary>A failure this version does not know; see the raw value.</summary>
    Unknown,
    /// <summary>Retries ended.</summary>
    RetryExhausted,
    /// <summary>The result of the handoff is not known.</summary>
    HandoffUnknown,
    /// <summary>The permission to send was withdrawn before it left.</summary>
    AuthorizationDenied,
    /// <summary>A permanent refusal.</summary>
    PermanentFailure,
    /// <summary>A recipient was suppressed before it left.</summary>
    RecipientSuppressed,
    /// <summary>The retry window of the organization ended.</summary>
    Expired,
    /// <summary>The virus check found a threat in an attachment when the message was about to leave.</summary>
    AttachmentRejected,
    /// <summary>The relay or the recipient's server takes no message of this size.</summary>
    MessageTooLarge
}

/// <summary>How the organization delivers.</summary>
public enum DeliveryTransport
{
    /// <summary>A transport this version does not know; see the raw value.</summary>
    Unknown,
    /// <summary>The relay of the installation.</summary>
    PlatformRelay,
    /// <summary>The relay of the organization.</summary>
    TenantRelay,
    /// <summary>Straight to the recipient's mail server.</summary>
    Direct
}

/// <summary>The outcome for one recipient.</summary>
public enum RecipientState
{
    /// <summary>A state this version does not know; see the raw value.</summary>
    Unknown,
    /// <summary>Not handed over yet.</summary>
    Pending,
    /// <summary>A relay accepted it; what happens after is known only from a later report.</summary>
    Relayed,
    /// <summary>The recipient's server accepted it. Not proof of inbox placement.</summary>
    Delivered,
    /// <summary>Temporary failure; it is tried again.</summary>
    Deferred,
    /// <summary>Permanent failure.</summary>
    Bounced,
    /// <summary>Not delivered for another final reason.</summary>
    Failed,
    /// <summary>The connection was lost during the handoff; it is not sent again.</summary>
    Uncertain,
    /// <summary>The recipient reported the message as spam.</summary>
    Complained
}

/// <summary>Why a recipient has its state.</summary>
public enum DeliveryReason
{
    /// <summary>A reason this version does not know; see the raw value.</summary>
    Unknown,
    /// <summary>The mailbox does not exist.</summary>
    MailboxUnknown,
    /// <summary>Refused.</summary>
    Rejected,
    /// <summary>The domain cannot receive mail.</summary>
    DomainInvalid,
    /// <summary>The domain declares that it receives no mail.</summary>
    NullMx,
    /// <summary>The message is too large for the destination.</summary>
    MessageTooLarge,
    /// <summary>A temporary refusal.</summary>
    Temporary,
    /// <summary>The destination limits the rate.</summary>
    Throttled,
    /// <summary>The DNS did not answer.</summary>
    DnsUnavailable,
    /// <summary>No connection could be made.</summary>
    ConnectionFailed,
    /// <summary>The destination's TLS policy could not be met.</summary>
    TlsPolicy,
    /// <summary>The retry window ended.</summary>
    Expired,
    /// <summary>The permission to send was withdrawn.</summary>
    AuthorizationDenied,
    /// <summary>The address is suppressed.</summary>
    RecipientSuppressed,
    /// <summary>The delivery option cannot be used.</summary>
    TransportUnavailable,
    /// <summary>The result of the handoff is not known.</summary>
    HandoffUnknown,
    /// <summary>A spam complaint.</summary>
    Complaint,
    /// <summary>An attachment was found to be a threat.</summary>
    AttachmentRejected
}

/// <summary>The status of one message: metadata only, no content and no address.</summary>
public sealed class MessageStatus
{
    /// <summary>The message.</summary>
    public required Guid MessageId { get; init; }

    /// <summary>The typed state.</summary>
    public MessageState State { get; init; }

    /// <summary>The state as the service wrote it.</summary>
    public required string RawState { get; init; }

    /// <summary>Handoffs attempted; there is no fixed maximum.</summary>
    public int AttemptCount { get; init; }

    /// <summary>When it was accepted.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>When it finished, if it has.</summary>
    public DateTimeOffset? CompletedAt { get; init; }

    /// <summary>The typed failure, or null.</summary>
    public MessageFailure? Failure { get; init; }

    /// <summary>The failure as the service wrote it, or null.</summary>
    public string? RawFailure { get; init; }

    /// <summary>Temporary bounces reported.</summary>
    public int TemporaryBounces { get; init; }

    /// <summary>Permanent bounces reported.</summary>
    public int HardBounces { get; init; }

    /// <summary>The typed transport, when known.</summary>
    public DeliveryTransport? Transport { get; init; }

    /// <summary>The transport as the service wrote it.</summary>
    public string? RawTransport { get; init; }

    /// <summary>One entry per envelope address.</summary>
    public IReadOnlyList<RecipientStatus> Recipients { get; init; } = [];
}

/// <summary>The status of one recipient, identified by position only.</summary>
public sealed class RecipientStatus
{
    /// <summary>Position in To, then Cc, then Bcc, from 0.</summary>
    public int Index { get; init; }

    /// <summary>The typed state.</summary>
    public RecipientState State { get; init; }

    /// <summary>The state as the service wrote it.</summary>
    public required string RawState { get; init; }

    /// <summary>Attempts for this recipient.</summary>
    public int AttemptCount { get; init; }

    /// <summary>The SMTP reply code of the sending session, if any.</summary>
    public int? SmtpCode { get; init; }

    /// <summary>The enhanced status code of the sending session, if any.</summary>
    public string? EnhancedStatus { get; init; }

    /// <summary>The typed reason, or null.</summary>
    public DeliveryReason? Reason { get; init; }

    /// <summary>The reason as the service wrote it, or null.</summary>
    public string? RawReason { get; init; }

    /// <summary>When this state was recorded.</summary>
    public DateTimeOffset UpdatedAt { get; init; }
}
