using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Mail;

public sealed record WebhookSigningSecret(Guid SecretId, ProtectedWebhookSecret Value);

/// <summary>One delivery leased to this process, with what is needed to send it.</summary>
/// <param name="Attempt">The number of this attempt, from 1.</param>
/// <param name="Event">Null for a test.</param>
/// <param name="Recipient">Only when the endpoint asked for it and the message still has it.</param>
/// <param name="Secrets">Newest first.</param>
public sealed record ClaimedWebhook(Guid TenantId, Guid DeliveryId, Guid LeaseToken, Guid EndpointId, string Url, int Attempt,
    Guid EventId, string Type, DateTimeOffset OccurredAt, MailEvent? Event, string? Recipient,
    IReadOnlyList<WebhookSigningSecret> Secrets)
{
    public override string ToString() => "ClaimedWebhook [redacted]";
}

public enum WebhookRecorded { LeaseLost, Recorded, EndpointDisabled }

/// <summary>The dispatcher's whole view of the database (003-FR-024).</summary>
public interface IWebhookDeliveryStore
{
    Task<IReadOnlyList<ClaimedWebhook>> ClaimAsync(TimeSpan lease, int limit, CancellationToken ct);
    /// <param name="nextAttempt">How long to wait before sending again; null when this was the last attempt.</param>
    Task<WebhookRecorded> CompleteAsync(ClaimedWebhook claimed, int? statusCode, TimeSpan duration, WebhookFailure? failure,
        TimeSpan? nextAttempt, CancellationToken ct);
    /// <summary>Puts a delivery back when nothing was sent, without using an attempt.</summary>
    Task PostponeAsync(ClaimedWebhook claimed, TimeSpan delay, CancellationToken ct);
    /// <summary>How many deliveries are due, with nothing about anyone.</summary>
    Task<long> BacklogAsync(CancellationToken ct);
}
