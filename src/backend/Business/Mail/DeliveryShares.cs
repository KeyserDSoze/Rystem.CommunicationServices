using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Mail;

/// <summary>The attempts each organization has among those a process makes at once, so that its slow relay holds no more
/// than its share of them (002). The attempts themselves stay fenced by their own leases.</summary>
public sealed class DeliveryShares(int perOrganization) : IDisposable
{
    private readonly SemaphoreSlim claiming = new(1, 1);
    private readonly Dictionary<Guid, int> held = [];
    private volatile bool stopped;

    /// <summary>Claims a unit of an organization that has room, counted until <see cref="Done"/>.</summary>
    public async Task<DeliveryLease?> ClaimAsync(IDeliveryStore store, IReadOnlyCollection<TransportKind> kinds,
        CancellationToken ct)
    {
        // One claim at a time, so that two attempts cannot both take the last place of an organization.
        await claiming.WaitAsync(ct);
        try
        {
            // Asked here, at the turn: the stop may have begun while waiting for it.
            if (stopped) return null;
            Guid[] full;
            lock (held) full = held.Where(x => x.Value >= perOrganization).Select(x => x.Key).ToArray();
            if (await store.ClaimAsync(kinds, full, ct) is not { } lease) return null;
            var organization = lease.Reference.TenantId;
            lock (held) held[organization] = held.GetValueOrDefault(organization) + 1;
            return lease;
        }
        finally { claiming.Release(); }
    }

    /// <summary>Nothing more is claimed, also by an attempt already waiting for its turn to claim.</summary>
    public void StopClaiming() => stopped = true;

    public void Done(Guid organization)
    {
        lock (held)
            if (held[organization] == 1) held.Remove(organization);
            else held[organization]--;
    }

    public void Dispose() => claiming.Dispose();
}
