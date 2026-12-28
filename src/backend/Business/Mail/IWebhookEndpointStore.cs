using Rystem.CommunicationServices.Business.Administration;

namespace Rystem.CommunicationServices.Business.Mail;

public enum WebhookOutcome
{
    Done, Forbidden, Conflict, Limit, Invalid, UrlNotAllowed, NotFound, TooMany, Inactive, Busy, TooLarge, ReplayQuota
}

/// <summary>An endpoint as an administrator reads it: its state and health, and no secret.</summary>
/// <param name="Types">Null: every type.</param>
public sealed record WebhookEndpoint(Guid Id, string Url, IReadOnlyList<string>? Types, bool IncludeRecipient, string State,
    string? DisabledReason, long Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? FailingSince,
    DateTimeOffset? LastSuccessAt, DateTimeOffset? LastFailureAt, string? LastFailure, int? LastStatus,
    DateTimeOffset? PreviousSecretExpiresAt, long Waiting, bool Testing)
{
    public override string ToString() => "WebhookEndpoint [redacted]";
}

public sealed record WebhookAttempt(int Number, DateTimeOffset At, int? StatusCode, int DurationMs, string? Failure);

public sealed record WebhookDelivery(Guid Id, Guid EventId, string Type, string State, int Attempts, bool Replayed,
    DateTimeOffset CreatedAt, DateTimeOffset? NextAttemptAt, DateTimeOffset? CompletedAt, IReadOnlyList<WebhookAttempt> History);

public sealed record NewWebhookEndpoint(Guid Id, string Url, IReadOnlyList<string>? Types, bool IncludeRecipient,
    Guid SecretId, ProtectedWebhookSecret Secret)
{
    public override string ToString() => "NewWebhookEndpoint [redacted]";
}

/// <summary>The endpoints of the actor's organization. Every change is checked again against the actor and audited
/// where it is made.</summary>
public interface IWebhookEndpointStore
{
    Task<IReadOnlyList<WebhookEndpoint>> ListAsync(MembershipActor actor, CancellationToken ct);
    Task<WebhookOutcome> CreateAsync(MembershipActor actor, NewWebhookEndpoint endpoint, CancellationToken ct);
    Task<WebhookOutcome> UpdateAsync(MembershipActor actor, Guid id, string url, IReadOnlyList<string>? types,
        bool includeRecipient, long expectedVersion, CancellationToken ct);
    Task<WebhookOutcome> SetEnabledAsync(MembershipActor actor, Guid id, bool enabled, long expectedVersion, CancellationToken ct);
    Task<WebhookOutcome> DeleteAsync(MembershipActor actor, Guid id, long expectedVersion, CancellationToken ct);
    Task<WebhookOutcome> TestAsync(MembershipActor actor, Guid id, Guid eventId, CancellationToken ct);
    Task<WebhookOutcome> RotateAsync(MembershipActor actor, Guid id, Guid secretId, ProtectedWebhookSecret secret,
        int overlapHours, long expectedVersion, CancellationToken ct);
    /// <summary>Newest first; <paramref name="before"/> is the last delivery of the page read before.</summary>
    Task<IReadOnlyList<WebhookDelivery>> DeliveriesAsync(MembershipActor actor, Guid id, string? state, Guid? before,
        int limit, CancellationToken ct);
    Task<WebhookOutcome> RedeliverAsync(MembershipActor actor, Guid id, Guid deliveryId, CancellationToken ct);
    Task<(WebhookOutcome Outcome, int Queued)> ReplayAsync(MembershipActor actor, Guid id, DateTimeOffset from, DateTimeOffset to,
        IReadOnlyList<string>? types, Guid replayId, CancellationToken ct);
}
