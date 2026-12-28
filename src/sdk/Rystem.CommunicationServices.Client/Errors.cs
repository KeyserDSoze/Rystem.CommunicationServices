using System.Net;

namespace Rystem.CommunicationServices.Client;

/// <summary>The stable error codes of the public API.</summary>
public enum RystemErrorCode
{
    /// <summary>The answer named no code.</summary>
    None,
    /// <summary>A code this version does not know; see <see cref="RystemApiException.Code"/>.</summary>
    Unknown,
    /// <summary>400: the unsubscribe option is not valid.</summary>
    InvalidUnsubscribe,
    /// <summary>400: the variables are not of an accepted shape or size.</summary>
    InvalidTemplateVariables,
    /// <summary>400: a variable the template reads is missing; see <see cref="RystemApiException.Variable"/>.</summary>
    MissingTemplateVariable,
    /// <summary>400: a variable has an unacceptable value; see <see cref="RystemApiException.Variable"/>.</summary>
    InvalidTemplateVariable,
    /// <summary>400: the rendered content exceeds the limits.</summary>
    TemplateRenderedTooLarge,
    /// <summary>400: the template rendered no body.</summary>
    TemplateRenderedEmpty,
    /// <summary>400: the rendered subject is blank, too long or has control characters.</summary>
    InvalidRenderedSubject,
    /// <summary>400 upload: the bytes received are not the announced ones.</summary>
    ContentMismatch,
    /// <summary>403: the template or version may not be used, or templates are off.</summary>
    TemplateUnavailable,
    /// <summary>403: the organization's Marketplace subscription is not active.</summary>
    SubscriptionInactive,
    /// <summary>403: the service of the API key is archived.</summary>
    ServiceArchived,
    /// <summary>403: the organization's sending is paused.</summary>
    SendingPaused,
    /// <summary>409: the idempotency key was used for something else.</summary>
    IdempotencyConflict,
    /// <summary>409: a recipient is suppressed; the whole message is refused.</summary>
    RecipientSuppressed,
    /// <summary>409: a recipient unsubscribed from this sender.</summary>
    RecipientUnsubscribed,
    /// <summary>409: hosted unsubscribe links are not set up.</summary>
    UnsubscribeUnavailable,
    /// <summary>409: the organization has no usable delivery option.</summary>
    TransportNotConfigured,
    /// <summary>409: the sender domain lacks a DNS record direct delivery needs.</summary>
    SenderDomainNotReady,
    /// <summary>409: an upload cannot be used (unknown, expired, deleted, not ready, or of another key or sender).</summary>
    UploadUnavailable,
    /// <summary>409: a file was not checked for viruses and now has to be.</summary>
    AttachmentScanRequired,
    /// <summary>409 upload: the same upload is still arriving.</summary>
    UploadInProgress,
    /// <summary>413 upload or 422 send: more or larger files than the organization allows.</summary>
    AttachmentLimitExceeded,
    /// <summary>415 upload: the media type cannot be attached.</summary>
    UnsupportedMediaType,
    /// <summary>422: more recipients than one message may have; see <see cref="RystemApiException.MaximumRecipients"/>.</summary>
    TooManyRecipients,
    /// <summary>422: the content filter judged the message spam or abuse.</summary>
    ContentRejected,
    /// <summary>422: attachments are off.</summary>
    AttachmentsDisabled,
    /// <summary>422 upload: the virus check found a threat.</summary>
    MalwareDetected,
    /// <summary>429: the sending allowance of the hour or day is used up; see <see cref="RystemApiException.Window"/>.</summary>
    SendingLimitReached,
    /// <summary>503: the content filter gave no verdict.</summary>
    ContentCheckUnavailable,
    /// <summary>503 upload: the virus scanner gave no verdict.</summary>
    ScannerUnavailable,
    /// <summary>503 upload: the content store cannot be used.</summary>
    ContentStorageUnavailable,
    /// <summary>503 upload: the organization's stored attachments reached their quota.</summary>
    StorageCapacityExceeded
}

/// <summary>The window of a sending limit.</summary>
public enum SendingWindow
{
    /// <summary>A window this version does not know; see the raw value.</summary>
    Unknown,
    /// <summary>Any 60 minutes.</summary>
    Hour,
    /// <summary>Any 24 hours.</summary>
    Day
}

/// <summary>The service refused a request, answered something unreadable or could not be reached. The message and this
/// text never contain the API key, an address, content or a file name.</summary>
public sealed class RystemApiException : Exception
{
    /// <summary>A failure without details.</summary>
    public RystemApiException() : this("The Rystem email API refused the request.") { }

    /// <summary>A failure with a message.</summary>
    public RystemApiException(string message) : base(message) { }

    /// <summary>A failure with a message and its cause.</summary>
    public RystemApiException(string message, Exception? innerException) : base(message, innerException) { }

    /// <summary>The HTTP status, or null when no answer arrived.</summary>
    public HttpStatusCode? StatusCode { get; init; }

    /// <summary>The typed error code.</summary>
    public RystemErrorCode ErrorCode { get; init; }

    /// <summary>The error code as the service wrote it, or null.</summary>
    public string? Code { get; init; }

    /// <summary>How long the service asks to wait.</summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>The idempotency key of the send or upload. Repeat a send with it and the same content.</summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>True when some attempt may have reached the service without a definitive refusal. For a send the
    /// message may then be on its way: sending it again with <see cref="IdempotencyKey"/> is safe, with a new key it may
    /// be delivered twice. A send that failed while uploading a file has not been accepted.</summary>
    public bool MayHaveBeenAccepted { get; init; }

    /// <summary>The name of the template variable at fault, never its value.</summary>
    public string? Variable { get; init; }

    /// <summary>The recipients one message may have, with <see cref="RystemErrorCode.TooManyRecipients"/>.</summary>
    public int? MaximumRecipients { get; init; }

    /// <summary>The used up window, with <see cref="RystemErrorCode.SendingLimitReached"/>.</summary>
    public SendingWindow? Window { get; init; }

    /// <summary>The window as the service wrote it.</summary>
    public string? RawWindow { get; init; }

    /// <summary>The position, from 0, of the attachment whose upload failed.</summary>
    public int? AttachmentIndex { get; init; }

    /// <summary>Whether the same request may succeed later.</summary>
    internal bool Transient { get; init; }

    /// <summary>A failed upload as the send that needed it reports it.</summary>
    internal RystemApiException ForAttachment(int position, string idempotencyKey, bool mayHaveBeenAccepted) =>
        new(FormattableString.Invariant($"{Message} Attachment at position {position}."), this)
        {
            StatusCode = StatusCode, ErrorCode = ErrorCode, Code = Code, RetryAfter = RetryAfter,
            IdempotencyKey = idempotencyKey, MayHaveBeenAccepted = mayHaveBeenAccepted, AttachmentIndex = position
        };
}

/// <summary>The caller cancelled a send or an upload. It says whether it may have been accepted meanwhile and which key
/// repeats it without a duplicate.</summary>
public sealed class RystemOperationCanceledException : OperationCanceledException
{
    /// <summary>A cancellation without details.</summary>
    public RystemOperationCanceledException(CancellationToken cancellationToken = default)
        : base("The operation was cancelled.", cancellationToken) { }

    /// <summary>The idempotency key of the operation.</summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>True when some attempt may have reached the service without a definitive refusal.</summary>
    public bool MayHaveBeenAccepted { get; init; }
}
