using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Business.Email;

public sealed record DkimRefreshLease(DkimPublicKey Key, long DomainVersion, long PublicationVersion);
public interface IDkimRefreshStore
{
    Task<DkimRefreshLease?> ClaimDkimAsync(CancellationToken ct);
    Task<bool> CompleteDkimAsync(DkimRefreshLease lease, DnsRefreshOutcome outcome, CancellationToken ct);
}

public sealed class DkimRefreshService(IDkimRefreshStore store, IDomainDns dns, DomainAdmissionPolicy policy)
{
    public async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        var lease = await store.ClaimDkimAsync(ct);
        if (lease is null) return false;
        var outcome = DnsRefreshOutcome.Missing;
        if (lease.Key.Identity.IsValid() && policy.IsAllowed(lease.Key.Identity.DomainName))
        {
            var records = await dns.ReadTxtAsync(lease.Key.Identity.TxtName, ct);
            outcome = records is null ? DnsRefreshOutcome.Unavailable :
                records.Count == 1 && string.Equals(records[0], lease.Key.TxtValue, StringComparison.Ordinal)
                    ? DnsRefreshOutcome.Verified : DnsRefreshOutcome.Missing;
        }
        await store.CompleteDkimAsync(lease, outcome, ct);
        return true;
    }
}
