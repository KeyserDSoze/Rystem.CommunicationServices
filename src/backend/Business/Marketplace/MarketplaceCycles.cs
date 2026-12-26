using Rystem.CommunicationServices.Domains.Marketplace;

namespace Rystem.CommunicationServices.Business.Marketplace;

/// <summary>One step of each background job: confirm a purchase, read a status, report a batch, read the days of usage.
/// Every step claims its work, so any number of replicas may run them (013-AC-06, AC-09, AC-13, AC-22).</summary>
public sealed class MarketplaceCycles(IMarketplaceWorkStore store, ILicensingHubClient hub, UsageMeters meters)
{
    /// <summary>Also below the hub's limits per event of a sensible consumption tag.</summary>
    public const int LargestBatch = 1000;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    // The hub counts requests by the minute.
    private static readonly TimeSpan Limited = TimeSpan.FromSeconds(30);
    // A status is read again within five minutes (013-AC-09), sooner after a failure.
    private static readonly TimeSpan ReadAgain = TimeSpan.FromSeconds(270), ReadSoon = TimeSpan.FromMinutes(1),
        UsageSoon = TimeSpan.FromMinutes(5);

    public async Task<bool> ConfirmAsync(CancellationToken ct)
    {
        if (await store.ClaimConfirmAsync(Lease, ct) is not { } claim) return false;
        var answer = await hub.ConfirmAsync(claim.SubscriptionId, ct);
        if (answer.Throttled) await store.PauseHubAsync(Limited, ct);
        await store.SaveConfirmAsync(claim.SubscriptionId, answer, RetryDelays.After(claim.Attempts), ct);
        return true;
    }

    public async Task<bool> ReconcileAsync(CancellationToken ct)
    {
        if (await store.ClaimStatusAsync(Lease, ct) is not { } claim) return false;
        var answer = await hub.StatusAsync(claim.SubscriptionId, ct);
        if (answer.Throttled) await store.PauseHubAsync(Limited, ct);
        var state = answer.Status is { } status ? HubStatus.Map(status.MarketplaceStatus, status.LicenseStatus) : null;
        await store.SaveStatusAsync(claim, state, answer, answer.Status is null ? ReadSoon : ReadAgain, ct);
        return true;
    }

    /// <returns>What happened to the batch, or null when nothing is waiting.</returns>
    public async Task<ReportOutcome?> ReportAsync(CancellationToken ct)
    {
        var lease = Guid.NewGuid();
        if (await store.ClaimUsageAsync(lease, Lease, LargestBatch, meters, ct) is not { } batch) return null;
        var answer = await hub.ReportAsync(batch, ct);
        if (answer.Outcome == ReportOutcome.Throttled) await store.PauseHubAsync(Limited, ct);
        await store.SaveUsageAsync(batch.Id, lease, answer, RetryDelays.After(batch.Attempts), ct);
        if (answer.Outcome == ReportOutcome.Inactive) await store.RefusedAsync(batch.SubscriptionId, ct);
        return answer.Outcome;
    }

    public async Task<bool> ReadUsageAsync(CancellationToken ct)
    {
        if (await store.ClaimUsageReadAsync(Lease, ct) is not { } subscriptionId) return false;
        var answer = await hub.UsageAsync(subscriptionId, ct);
        if (answer.Throttled) await store.PauseHubAsync(Limited, ct);
        await store.SaveUsageReadAsync(subscriptionId, answer, UsageSoon, ct);
        return true;
    }

    public Task PurgeAsync(CancellationToken ct) => store.PurgeAsync(ct);
}
