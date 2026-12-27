using Rystem.CommunicationServices.Business.Administration;

namespace Rystem.CommunicationServices.Business.Marketplace;

/// <summary>One report of usage to the hub, with what the hub said it costs.</summary>
public sealed record UsageReport(string Meter, string TagCode, int Quantity, DateTimeOffset CreatedAt,
    DateTimeOffset? ReportedAt, string? Error, UsageRating? Rating, bool Lost = false);

/// <summary>One thing the platform counts: the hub's allowance for its tag, and what was reported and still waits.</summary>
public sealed record MeterUsage(string? Meter, string? TagCode, Allowance? Allowance, long ReportedUnits,
    long PendingUnits);

/// <summary>The hub's figures of one tag on one day. A missing cost is not rated yet.</summary>
public sealed record TagUsage(string? Meter, string TagCode, decimal? Quantity, decimal? IncludedQuantity,
    decimal? BillableQuantity, decimal? RatedPau);

public sealed record UsageDay(string Date, IReadOnlyList<TagUsage> Tags, HubMeteringEvent? UsageEvent);

/// <summary>What one service was counted in the current period: a quantity, never a cost, which the hub gives for the
/// subscription as a whole (014-AC-11).</summary>
public sealed record ServiceUsage(Guid ServiceId, string Name, bool Archived, string Meter, long Units);

/// <summary>What an organization sees of its subscription (013-AC-14, AC-22). Included, used, billable and cost are the
/// hub's, as given; reported and pending are what this platform counted.</summary>
public sealed record SubscriptionView(string SubscriptionId, string State, string? PlanId, int? Seats, bool IsTest,
    bool IsFreeTrial, DateTimeOffset? TermStart, DateTimeOffset? TermEnd, DateTimeOffset? StatusCheckedAt,
    string? StatusError, IReadOnlyList<MeterUsage> Meters, bool? Billed, DateTimeOffset? UsageReadAt,
    IReadOnlyList<UsageDay> Days, IReadOnlyList<UsageReport> Reports)
{
    public IReadOnlyList<ServiceUsage> Services { get; init; } = [];
    public HubFee? Fee { get; init; }

    public override string ToString() => "SubscriptionView";
}

public interface IMarketplaceViewStore
{
    Task<bool> HasSubscriptionAsync(Guid tenantId, CancellationToken ct);
    Task<SubscriptionView?> FindAsync(Guid tenantId, CancellationToken ct);
    /// <returns>Every subscription as JSON, or null unless the actor is the platform operator now.</returns>
    Task<string?> OverviewAsync(MembershipActor actor, CancellationToken ct);
}
