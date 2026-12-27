using Rystem.CommunicationServices.Domains.Marketplace;

namespace Rystem.CommunicationServices.Business.Marketplace;

/// <summary>Who submitted the purchase: the identity Microsoft Entra ID gave, never an address.</summary>
public sealed record Buyer(Guid EntraTenantId, Guid EntraObjectId, string? Email)
{
    public override string ToString() => "Buyer [redacted]";
}

public sealed record SubscriptionDetails(string? OfferId, string? PlanId, int? Seats, bool? IsTest, bool? IsFreeTrial,
    DateTimeOffset? TermStart, DateTimeOffset? TermEnd, string? CustomerName, string? CustomerEmail)
{
    public override string ToString() => "SubscriptionDetails [redacted]";
}

/// <summary>One verified webhook about one subscription.</summary>
public sealed record MarketplaceNotification(string IdempotencyKey, string EventId, string Type, string SubscriptionId,
    DateTimeOffset OccurredAt, SubscriptionDetails Details, Buyer? Buyer)
{
    public override string ToString() => Type;
}

/// <summary>The organization a purchase creates, with its first administrator.</summary>
public sealed record NewOrganization(Guid TenantId, Guid AdministratorId, string Name, string Username, Buyer Buyer)
{
    public override string ToString() => "NewOrganization [redacted]";
}

public enum NotificationOutcome { Applied, Duplicate, Ignored }

public interface IMarketplaceWebhookStore
{
    Task<NotificationOutcome> ApplyAsync(MarketplaceNotification notification, StateChange? change,
        NewOrganization? organization, bool missingBuyer, TimeSpan confirmDelay, CancellationToken ct);
}

/// <summary>What the hub answered to a confirm; the error is a short code. Throttled: the key's limit is reached.</summary>
public sealed record ConfirmAnswer(bool Confirmed, string? Error = null, bool Throttled = false);

public sealed record Allowance(string TagCode, decimal IncludedQuantity, decimal UsedQuantity, decimal RemainingQuantity,
    decimal BillableQuantity, DateTimeOffset? PeriodStart, DateTimeOffset? PeriodEnd);

/// <summary>The recurring part of the price, as the hub returns it. An older hub returns none.</summary>
public sealed record HubFee(string? Accrual, decimal? MonthlyPau, decimal? AccruedPau, DateTimeOffset? PeriodStart,
    DateTimeOffset? PeriodEnd);

public sealed record HubSubscriptionStatus(string? MarketplaceStatus, string? LicenseStatus, string? PlanId,
    DateTimeOffset? TermStart, DateTimeOffset? TermEnd, IReadOnlyList<Allowance>? Allowances, HubFee? Fee = null);

public sealed record StatusAnswer(HubSubscriptionStatus? Status, string? Error = null, bool Throttled = false);

/// <summary>What the platform counts, each with the hub tag it is reported under.</summary>
public sealed record UsageMeters(IReadOnlyDictionary<string, string> Tags)
{
    public string? MeterOf(string tag) => Tags.FirstOrDefault(x => x.Value == tag).Key;
}

/// <summary>Usage sent in one request. Its identifier is the Idempotency-Key and it never changes.</summary>
public sealed record UsageBatch(Guid Id, string SubscriptionId, string TagCode, int Quantity, DateTimeOffset OccurredAt,
    int Attempts);

/// <summary>What the hub said a report costs. What it did not say stays unknown: nothing is computed here.</summary>
public sealed record UsageRating(decimal? RatedPau, decimal? IncludedQuantity, decimal? BillableQuantity,
    decimal? RemainingQuantity);

public enum ReportOutcome { Reported, Inactive, Throttled, Failed }
public sealed record ReportAnswer(ReportOutcome Outcome, string? Error = null, UsageRating? Rating = null);

public sealed record HubTagUsage(string TagCode, decimal? Quantity, decimal? IncludedQuantity, decimal? BillableQuantity,
    decimal? RatedPau);

/// <summary>What the hub sent to Microsoft for a day.</summary>
public sealed record HubMeteringEvent(decimal? Quantity, string? Dimension, string? Status, decimal? FeePau = null,
    decimal? LatePau = null);

public sealed record HubUsageDay(string Date, IReadOnlyList<HubTagUsage> Tags, HubMeteringEvent? UsageEvent);
/// <summary>EndedAt: the instant of the suspension or cancellation as the hub recorded it.</summary>
public sealed record HubUsage(bool? Billed, IReadOnlyList<HubUsageDay> Days, DateTimeOffset? EndedAt = null);
public sealed record UsageReadAnswer(HubUsage? Usage, string? Error = null, bool Throttled = false);

public interface ILicensingHubClient
{
    Task<ConfirmAnswer> ConfirmAsync(string subscriptionId, CancellationToken ct);
    Task<StatusAnswer> StatusAsync(string subscriptionId, CancellationToken ct);
    Task<ReportAnswer> ReportAsync(UsageBatch batch, CancellationToken ct);
    /// <summary>The hub's reconciliation of the last days.</summary>
    Task<UsageReadAnswer> UsageAsync(string subscriptionId, CancellationToken ct);
}

public sealed record ConfirmClaim(string SubscriptionId, int Attempts);
public sealed record StatusClaim(string SubscriptionId, long Revision);

/// <summary>Claims are leases: any replica may work, and a lost one is taken again. A claim also takes one call of the
/// hub's budget, so there may be work and no claim.</summary>
public interface IMarketplaceWorkStore
{
    Task<ConfirmClaim?> ClaimConfirmAsync(TimeSpan lease, CancellationToken ct);
    Task SaveConfirmAsync(string subscriptionId, ConfirmAnswer answer, TimeSpan retry, CancellationToken ct);
    Task<StatusClaim?> ClaimStatusAsync(TimeSpan lease, CancellationToken ct);
    Task SaveStatusAsync(StatusClaim claim, SubscriptionState? state, StatusAnswer answer, TimeSpan next, CancellationToken ct);
    Task<UsageBatch?> ClaimUsageAsync(Guid lease, TimeSpan duration, int maximum, UsageMeters meters, CancellationToken ct);
    Task SaveUsageAsync(Guid batch, Guid lease, ReportAnswer answer, TimeSpan retry, CancellationToken ct);
    Task<string?> ClaimUsageReadAsync(TimeSpan lease, CancellationToken ct);
    Task SaveUsageReadAsync(string subscriptionId, UsageReadAnswer answer, TimeSpan retry, CancellationToken ct);
    /// <summary>The hub takes no usage of this subscription: stop sending until its status says otherwise.</summary>
    Task RefusedAsync(string subscriptionId, CancellationToken ct);
    /// <summary>No replica is given a claim for that long.</summary>
    Task PauseHubAsync(TimeSpan duration, CancellationToken ct);
    Task PurgeAsync(CancellationToken ct);
}
