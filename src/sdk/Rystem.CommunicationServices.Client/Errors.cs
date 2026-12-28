using System.Net;

namespace Rystem.CommunicationServices.Client;

/// <summary>The stable error codes of the public API. A code keeps its number: a new one takes the next, wherever it
/// is listed.</summary>
public enum RystemErrorCode
{
    /// <summary>The answer named no code.</summary>
    None = 0,
    /// <summary>A code this version does not know; see <see cref="RystemApiException.Code"/>.</summary>
    Unknown = 1,
    /// <summary>400: the unsubscribe option is not valid.</summary>
    InvalidUnsubscribe = 2,
    /// <summary>400: the variables are not of an accepted shape or size.</summary>
    InvalidTemplateVariables = 3,
    /// <summary>400: a variable the template reads is missing; see <see cref="RystemApiException.Variable"/>.</summary>
    MissingTemplateVariable = 4,
    /// <summary>400: a variable has an unacceptable value; see <see cref="RystemApiException.Variable"/>.</summary>
    InvalidTemplateVariable = 5,
    /// <summary>400: the rendered content exceeds the limits.</summary>
    TemplateRenderedTooLarge = 6,
    /// <summary>400: the template rendered no body.</summary>
    TemplateRenderedEmpty = 7,
    /// <summary>400: the rendered subject is blank, too long or has control characters.</summary>
    InvalidRenderedSubject = 8,
    /// <summary>400 upload: the bytes received are not the announced ones.</summary>
    ContentMismatch = 9,
    /// <summary>403: the template or version may not be used, or templates are off.</summary>
    TemplateUnavailable = 10,
    /// <summary>403: the organization's Marketplace subscription is not active.</summary>
    SubscriptionInactive = 11,
    /// <summary>403: the service of the API key is archived.</summary>
    ServiceArchived = 12,
    /// <summary>403: the organization's sending is paused.</summary>
    SendingPaused = 13,
    /// <summary>409: the idempotency key was used for something else.</summary>
    IdempotencyConflict = 14,
    /// <summary>409: a recipient is suppressed; the whole message is refused.</summary>
    RecipientSuppressed = 15,
    /// <summary>409: a recipient unsubscribed from this sender.</summary>
    RecipientUnsubscribed = 16,
    /// <summary>409: hosted unsubscribe links are not set up.</summary>
    UnsubscribeUnavailable = 17,
    /// <summary>409: the organization has no usable delivery option.</summary>
    TransportNotConfigured = 18,
    /// <summary>409: the sender domain lacks a DNS record direct delivery needs.</summary>
    SenderDomainNotReady = 19,
    /// <summary>409: an upload cannot be used (unknown, expired, deleted, not ready, or of another key or sender).</summary>
    UploadUnavailable = 20,
    /// <summary>409: a file was not checked for viruses and now has to be.</summary>
    AttachmentScanRequired = 21,
    /// <summary>409 upload: the same upload is still arriving.</summary>
    UploadInProgress = 22,
    /// <summary>413 upload or 422 send: more or larger files than the organization allows.</summary>
    AttachmentLimitExceeded = 23,
    /// <summary>415 upload: the media type cannot be attached.</summary>
    UnsupportedMediaType = 24,
    /// <summary>422: more recipients than one message may have; see <see cref="RystemApiException.MaximumRecipients"/>.</summary>
    TooManyRecipients = 25,
    /// <summary>422: the content filter judged the message spam or abuse.</summary>
    ContentRejected = 26,
    /// <summary>422: attachments are off.</summary>
    AttachmentsDisabled = 27,
    /// <summary>422 upload: the virus check found a threat.</summary>
    MalwareDetected = 28,
    /// <summary>429: the sending allowance of the hour or day is used up; see <see cref="RystemApiException.Window"/>.</summary>
    SendingLimitReached = 29,
    /// <summary>503: the content filter gave no verdict.</summary>
    ContentCheckUnavailable = 30,
    /// <summary>503 upload: the virus scanner gave no verdict.</summary>
    ScannerUnavailable = 31,
    /// <summary>503 upload: the content store cannot be used.</summary>
    ContentStorageUnavailable = 32,
    /// <summary>503 upload: the stored attachments of the organization, or those of the API key that no message has used
    /// yet, reached their quota.</summary>
    StorageCapacityExceeded = 33,
    /// <summary>429 upload: the API key or its organization has as many uploads in progress as it may.</summary>
    UploadConcurrencyLimit = 34,
    /// <summary>408 upload: the file arrived too slowly; nothing was stored. The service says so while the file is still
    /// being sent and closes the connection, so often only a broken connection is seen, with <see cref="None"/>.</summary>
    UploadTooSlow = 35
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

    /// <summary>True when some attempt of this call may have reached the service without a definitive refusal. For a send
    /// the message may then be on its way: sending it again with <see cref="IdempotencyKey"/> is safe, with a new key it
    /// may be delivered twice. It says nothing of an earlier call with the same key: false after a failed upload means
    /// that this call submitted no message.</summary>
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

    /// <summary>True when some attempt of this call may have reached the service without a definitive refusal. It says
    /// nothing of an earlier call with the same key.</summary>
    public bool MayHaveBeenAccepted { get; init; }
}
