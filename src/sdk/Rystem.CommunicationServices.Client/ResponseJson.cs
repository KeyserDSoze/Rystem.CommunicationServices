using System.Text.Json;

namespace Rystem.CommunicationServices.Client;

/// <summary>Tolerant reading of the answers: unknown members are ignored and unknown values keep their text. What is
/// required and missing makes the whole answer unreadable.</summary>
internal static class ResponseJson
{
    public static SendReceipt Receipt(JsonElement root, string idempotencyKey) => new()
    {
        MessageId = root.GetProperty("messageId").GetGuid(),
        Duplicate = root.GetProperty("duplicate").GetBoolean(),
        TemplateVersion = Number(root, "templateVersion"),
        IdempotencyKey = idempotencyKey
    };

    public static StagedUpload Upload(JsonElement root)
    {
        var state = Required(root, "state");
        var scan = Text(root, "scan");
        return new()
        {
            UploadId = root.GetProperty("uploadId").GetGuid(),
            State = state switch
            {
                "receiving" => UploadState.Receiving,
                "ready" => UploadState.Ready,
                "rejected" => UploadState.Rejected,
                "expired" => UploadState.Expired,
                "deleted" => UploadState.Deleted,
                _ => UploadState.Unknown
            },
            RawState = state,
            Length = root.GetProperty("length").GetInt64(),
            Sha256 = Required(root, "sha256"),
            Scan = scan switch
            {
                null => null,
                "clean" => ScanVerdict.Clean,
                "not_scanned" => ScanVerdict.NotScanned,
                "infected" => ScanVerdict.Infected,
                _ => ScanVerdict.Unknown
            },
            RawScan = scan,
            ExpiresAt = root.GetProperty("expiresAt").GetDateTimeOffset(),
            Duplicate = root.TryGetProperty("duplicate", out var duplicate) && duplicate.GetBoolean()
        };
    }

    public static MessageStatus Status(JsonElement root)
    {
        var state = Required(root, "state");
        var failure = Text(root, "failure");
        var transport = Text(root, "transport");
        return new()
        {
            MessageId = root.GetProperty("messageId").GetGuid(),
            State = State(state), RawState = state,
            AttemptCount = Number(root, "attemptCount") ?? 0,
            CreatedAt = root.GetProperty("createdAt").GetDateTimeOffset(),
            CompletedAt = Time(root, "completedAt"),
            Failure = failure is null ? null : Failure(failure), RawFailure = failure,
            TemporaryBounces = Number(root, "temporaryBounces") ?? 0,
            HardBounces = Number(root, "hardBounces") ?? 0,
            Transport = transport is null ? null : Transport(transport), RawTransport = transport,
            Recipients = root.TryGetProperty("recipients", out var recipients)
                ? [.. recipients.EnumerateArray().Select(Recipient)] : []
        };
    }

    private static RecipientStatus Recipient(JsonElement item)
    {
        var state = Required(item, "state");
        var reason = Text(item, "reason");
        return new()
        {
            Index = item.GetProperty("index").GetInt32(),
            State = RecipientStateOf(state), RawState = state,
            AttemptCount = Number(item, "attemptCount") ?? 0,
            SmtpCode = Number(item, "smtpCode"),
            EnhancedStatus = Text(item, "enhancedStatus"),
            Reason = reason is null ? null : Reason(reason), RawReason = reason,
            UpdatedAt = item.GetProperty("updatedAt").GetDateTimeOffset()
        };
    }

    public static EmailEventPage Events(JsonElement root) => new()
    {
        Events = [.. root.GetProperty("events").EnumerateArray().Select(Event)],
        NextAfter = Number(root, "nextAfter")
    };

    public static EmailEvent Event(JsonElement root)
    {
        var type = Required(root, "type");
        var data = root.GetProperty("data");
        var transport = Text(data, "transport");
        var reason = Text(data, "reason");
        return new()
        {
            SpecVersion = Required(root, "specVersion"),
            Id = Required(root, "id"),
            Type = EventType(type), RawType = type,
            OccurredAt = root.GetProperty("occurredAt").GetDateTimeOffset(),
            TenantId = root.GetProperty("tenantId").GetGuid(),
            MessageId = data.TryGetProperty("messageId", out var message) && message.ValueKind != JsonValueKind.Null
                ? message.GetGuid() : null,
            Sequence = Number(data, "sequence"),
            RecipientIndex = Number(data, "recipientIndex"),
            Recipient = Text(data, "recipient"),
            Transport = transport is null ? null : Transport(transport), RawTransport = transport,
            Attempt = Number(data, "attempt"),
            SmtpCode = Number(data, "smtpCode"),
            EnhancedStatus = Text(data, "enhancedStatus"),
            Reason = reason is null ? null : Reason(reason), RawReason = reason,
            IsFinal = data.TryGetProperty("final", out var final) && final.ValueKind != JsonValueKind.Null
                ? final.GetBoolean() : null
        };
    }

    private static string Required(JsonElement element, string name) =>
        element.GetProperty(name).GetString() ?? throw new JsonException("A required value is null.");

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.GetString() : null;

    private static int? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.GetInt32() : null;

    private static DateTimeOffset? Time(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.GetDateTimeOffset() : null;

    private static MessageState State(string value) => value switch
    {
        "pending" => MessageState.Pending,
        "leased" => MessageState.Leased,
        "handing_off" => MessageState.HandingOff,
        "accepted_by_transport" => MessageState.AcceptedByTransport,
        "failed" => MessageState.Failed,
        "uncertain" => MessageState.Uncertain,
        _ => MessageState.Unknown
    };

    private static MessageFailure Failure(string value) => value switch
    {
        "retry_exhausted" => MessageFailure.RetryExhausted,
        "handoff_unknown" => MessageFailure.HandoffUnknown,
        "authorization_denied" => MessageFailure.AuthorizationDenied,
        "permanent_failure" => MessageFailure.PermanentFailure,
        "recipient_suppressed" => MessageFailure.RecipientSuppressed,
        "expired" => MessageFailure.Expired,
        "attachment_rejected" => MessageFailure.AttachmentRejected,
        "message_too_large" => MessageFailure.MessageTooLarge,
        _ => MessageFailure.Unknown
    };

    private static DeliveryTransport Transport(string value) => value switch
    {
        "platform_relay" => DeliveryTransport.PlatformRelay,
        "tenant_relay" => DeliveryTransport.TenantRelay,
        "direct" => DeliveryTransport.Direct,
        _ => DeliveryTransport.Unknown
    };

    private static RecipientState RecipientStateOf(string value) => value switch
    {
        "pending" => RecipientState.Pending,
        "relayed" => RecipientState.Relayed,
        "delivered" => RecipientState.Delivered,
        "deferred" => RecipientState.Deferred,
        "bounced" => RecipientState.Bounced,
        "failed" => RecipientState.Failed,
        "uncertain" => RecipientState.Uncertain,
        "complained" => RecipientState.Complained,
        _ => RecipientState.Unknown
    };

    private static DeliveryReason Reason(string value) => value switch
    {
        "mailbox_unknown" => DeliveryReason.MailboxUnknown,
        "rejected" => DeliveryReason.Rejected,
        "domain_invalid" => DeliveryReason.DomainInvalid,
        "null_mx" => DeliveryReason.NullMx,
        "message_too_large" => DeliveryReason.MessageTooLarge,
        "temporary" => DeliveryReason.Temporary,
        "throttled" => DeliveryReason.Throttled,
        "dns_unavailable" => DeliveryReason.DnsUnavailable,
        "connection_failed" => DeliveryReason.ConnectionFailed,
        "tls_policy" => DeliveryReason.TlsPolicy,
        "expired" => DeliveryReason.Expired,
        "authorization_denied" => DeliveryReason.AuthorizationDenied,
        "recipient_suppressed" => DeliveryReason.RecipientSuppressed,
        "transport_unavailable" => DeliveryReason.TransportUnavailable,
        "handoff_unknown" => DeliveryReason.HandoffUnknown,
        "complaint" => DeliveryReason.Complaint,
        "attachment_rejected" => DeliveryReason.AttachmentRejected,
        _ => DeliveryReason.Unknown
    };

    private static EmailEventType EventType(string value) => value switch
    {
        "email.accepted" => EmailEventType.Accepted,
        "email.relayed" => EmailEventType.Relayed,
        "email.delivered" => EmailEventType.Delivered,
        "email.deferred" => EmailEventType.Deferred,
        "email.bounced" => EmailEventType.Bounced,
        "email.failed" => EmailEventType.Failed,
        "email.uncertain" => EmailEventType.Uncertain,
        "email.complained" => EmailEventType.Complained,
        "webhook.test" => EmailEventType.WebhookTest,
        _ => EmailEventType.Unknown
    };

    public static SendingWindow Window(string value) => value switch
    {
        "hour" => SendingWindow.Hour,
        "day" => SendingWindow.Day,
        _ => SendingWindow.Unknown
    };

    public static RystemErrorCode ErrorCode(string? code) => code switch
    {
        null => RystemErrorCode.None,
        "invalid_unsubscribe" => RystemErrorCode.InvalidUnsubscribe,
        "invalid_template_variables" => RystemErrorCode.InvalidTemplateVariables,
        "missing_template_variable" => RystemErrorCode.MissingTemplateVariable,
        "invalid_template_variable" => RystemErrorCode.InvalidTemplateVariable,
        "template_rendered_too_large" => RystemErrorCode.TemplateRenderedTooLarge,
        "template_rendered_empty" => RystemErrorCode.TemplateRenderedEmpty,
        "invalid_rendered_subject" => RystemErrorCode.InvalidRenderedSubject,
        "content_mismatch" => RystemErrorCode.ContentMismatch,
        "template_unavailable" => RystemErrorCode.TemplateUnavailable,
        "subscription_inactive" => RystemErrorCode.SubscriptionInactive,
        "service_archived" => RystemErrorCode.ServiceArchived,
        "sending_paused" => RystemErrorCode.SendingPaused,
        "idempotency_conflict" => RystemErrorCode.IdempotencyConflict,
        "recipient_suppressed" => RystemErrorCode.RecipientSuppressed,
        "recipient_unsubscribed" => RystemErrorCode.RecipientUnsubscribed,
        "unsubscribe_unavailable" => RystemErrorCode.UnsubscribeUnavailable,
        "transport_not_configured" => RystemErrorCode.TransportNotConfigured,
        "sender_domain_not_ready" => RystemErrorCode.SenderDomainNotReady,
        "upload_unavailable" => RystemErrorCode.UploadUnavailable,
        "attachment_scan_required" => RystemErrorCode.AttachmentScanRequired,
        "upload_in_progress" => RystemErrorCode.UploadInProgress,
        "attachment_limit_exceeded" => RystemErrorCode.AttachmentLimitExceeded,
        "unsupported_media_type" => RystemErrorCode.UnsupportedMediaType,
        "too_many_recipients" => RystemErrorCode.TooManyRecipients,
        "content_rejected" => RystemErrorCode.ContentRejected,
        "attachments_disabled" => RystemErrorCode.AttachmentsDisabled,
        "malware_detected" => RystemErrorCode.MalwareDetected,
        "sending_limit_reached" => RystemErrorCode.SendingLimitReached,
        "content_check_unavailable" => RystemErrorCode.ContentCheckUnavailable,
        "scanner_unavailable" => RystemErrorCode.ScannerUnavailable,
        "content_storage_unavailable" => RystemErrorCode.ContentStorageUnavailable,
        "storage_capacity_exceeded" => RystemErrorCode.StorageCapacityExceeded,
        "upload_concurrency_limit" => RystemErrorCode.UploadConcurrencyLimit,
        "upload_too_slow" => RystemErrorCode.UploadTooSlow,
        _ => RystemErrorCode.Unknown
    };
}
