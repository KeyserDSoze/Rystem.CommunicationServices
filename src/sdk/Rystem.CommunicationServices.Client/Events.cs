namespace Rystem.CommunicationServices.Client;

/// <summary>What happened. Values a newer service adds are <see cref="Unknown"/>.</summary>
public enum EmailEventType
{
    /// <summary>A type this version does not know; see the raw value.</summary>
    Unknown,
    /// <summary><c>email.accepted</c>: the service accepted the message.</summary>
    Accepted,
    /// <summary><c>email.relayed</c>: a relay accepted it.</summary>
    Relayed,
    /// <summary><c>email.delivered</c>: the recipient's server accepted it.</summary>
    Delivered,
    /// <summary><c>email.deferred</c>: a temporary failure.</summary>
    Deferred,
    /// <summary><c>email.bounced</c>: the address permanently failed.</summary>
    Bounced,
    /// <summary><c>email.failed</c>: not delivered for another reason.</summary>
    Failed,
    /// <summary><c>email.uncertain</c>: the result of the handoff is unknown.</summary>
    Uncertain,
    /// <summary><c>email.complained</c>: the recipient reported spam.</summary>
    Complained,
    /// <summary><c>webhook.test</c>: a test asked for in the portal.</summary>
    WebhookTest
}

/// <summary>One change of a message or of one of its recipients, as the events route and webhooks carry it. Events may
/// arrive twice and out of order: deduplicate by <see cref="Id"/> and order by <see cref="Sequence"/>.</summary>
public sealed class EmailEvent
{
    /// <summary>The version of this envelope; a breaking change increments it.</summary>
    public string SpecVersion { get; init; } = "1";

    /// <summary>The unique ID of the event, the same in every delivery of it.</summary>
    public required string Id { get; init; }

    /// <summary>The typed kind.</summary>
    public EmailEventType Type { get; init; }

    /// <summary>The kind as the service wrote it.</summary>
    public required string RawType { get; init; }

    /// <summary>When it happened.</summary>
    public DateTimeOffset OccurredAt { get; init; }

    /// <summary>The organization.</summary>
    public Guid TenantId { get; init; }

    /// <summary>The message; null for an event that is about no message.</summary>
    public Guid? MessageId { get; init; }

    /// <summary>Increases strictly within one message.</summary>
    public int? Sequence { get; init; }

    /// <summary>Position of the recipient in To, then Cc, then Bcc; null for a message event.</summary>
    public int? RecipientIndex { get; init; }

    /// <summary>The recipient's address: only in a webhook of an endpoint that asked for it.</summary>
    public string? Recipient { get; init; }

    /// <summary>The typed transport, when known.</summary>
    public DeliveryTransport? Transport { get; init; }

    /// <summary>The transport as the service wrote it.</summary>
    public string? RawTransport { get; init; }

    /// <summary>The attempt of the recipient.</summary>
    public int? Attempt { get; init; }

    /// <summary>The SMTP reply code.</summary>
    public int? SmtpCode { get; init; }

    /// <summary>The enhanced status code.</summary>
    public string? EnhancedStatus { get; init; }

    /// <summary>The typed reason.</summary>
    public DeliveryReason? Reason { get; init; }

    /// <summary>The reason as the service wrote it.</summary>
    public string? RawReason { get; init; }

    /// <summary>False when a later event about the same recipient may still follow.</summary>
    public bool? IsFinal { get; init; }
}

/// <summary>Events of one message, oldest first.</summary>
public sealed class EmailEventPage
{
    /// <summary>The events after the requested sequence.</summary>
    public required IReadOnlyList<EmailEvent> Events { get; init; }

    /// <summary>The sequence to ask after for the next page; null when nothing more is known yet.</summary>
    public int? NextAfter { get; init; }
}
