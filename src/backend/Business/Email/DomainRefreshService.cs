using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Business.Email;

public sealed record DomainRefreshLease(Guid TenantId, Guid DomainId, string Name, string TxtValue, Guid LeaseId, long Version)
{
    public string TxtName => "_rystem-verification." + Name;
}

public enum DnsRefreshOutcome { Missing = 0, Verified = 1, Unavailable = 2 }

public interface IDomainRefreshStore
{
    Task<DomainRefreshLease?> ClaimAsync(CancellationToken ct);
    Task<bool> CompleteAsync(DomainRefreshLease lease, DnsRefreshOutcome outcome, CancellationToken ct);
}

public sealed class DomainRefreshService(IDomainRefreshStore store, IDomainDns dns, DomainAdmissionPolicy policy)
{
    public async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        var lease = await store.ClaimAsync(ct);
        if (lease is null) return false;
        if (!policy.IsAllowed(lease.Name))
        {
            await store.CompleteAsync(lease, DnsRefreshOutcome.Missing, ct);
            return true;
        }
        var records = await dns.ReadTxtAsync(lease.TxtName, ct);
        var outcome = records is null ? DnsRefreshOutcome.Unavailable :
            records.Contains(lease.TxtValue, StringComparer.Ordinal) ? DnsRefreshOutcome.Verified : DnsRefreshOutcome.Missing;
        await store.CompleteAsync(lease, outcome, ct);
        return true;
    }
}
