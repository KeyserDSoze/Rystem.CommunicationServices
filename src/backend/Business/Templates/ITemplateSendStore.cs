using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Business.Templates;

public enum TemplatedSendStatus
{
    Denied, New, Enqueued, Duplicate, Conflict, Throttled, CapacityExceeded, RecipientSuppressed, TransportNotConfigured,
    Unavailable, InvalidVariables, MissingVariable, InvalidVariable, RenderedTooLarge, RenderedEmpty, InvalidSubject, SenderDomainNotReady,
    RecipientUnsubscribed, UnsubscribeUnavailable, SubscriptionInactive, ServiceArchived, SendingRefused, ContentRejected,
    ContentUnchecked, UploadUnavailable, AttachmentsDisabled,
    AttachmentLimitExceeded, AttachmentScanRequired
}

/// <summary>Variable is a name path of the template, never a value.</summary>
public sealed record TemplatedSendResult(TemplatedSendStatus Status, Guid? MessageId = null, int? Version = null,
    string? Variable = null, SendingRefusal? Refusal = null);

public sealed record PublishedTemplate(int Version, TemplateSource Source)
{
    public override string ToString() => "PublishedTemplate [redacted]";
}

/// <summary>The send side of templates, available to the role that enqueues mail.</summary>
public interface ITemplateSendStore : IUploadReferences
{
    /// <summary>New when the idempotency key is unused; decided without reading any template.</summary>
    Task<TemplatedSendResult> ReplayAsync(ApiKeySendFence fence, string idempotencyKey, byte[] requestFingerprint,
        CancellationToken ct);
    /// <summary>Null when this sender and key may not use a published version of the template now.</summary>
    Task<PublishedTemplate?> ReadAsync(ApiKeySendFence fence, Guid templateId, int? version, CancellationToken ct);
    Task<TemplatedSendResult> EnqueueAsync(ApiKeySendFence fence, EmailSubmission submission, Guid templateId, int version,
        byte[] requestFingerprint, CancellationToken ct);

    /// <summary>Counts a message the content filter refused.</summary>
    Task ContentRefusedAsync(ApiKeySendFence fence, CancellationToken ct);

    /// <returns>Null when the key or the sender no longer exists.</returns>
    Task<SendingPrecheck?> PrecheckAsync(ApiKeySendFence fence, int recipients, CancellationToken ct);
}
