using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Business.Mail;

/// <summary>The platform values the return-path records of a sender domain point at.</summary>
public sealed record DirectDns(string? BounceHost, string? SpfInclude, string ReturnPathLabel);

/// <param name="Ready">Every record direct delivery requires, and an active published DKIM key.</param>
/// <param name="Missing">Record identifiers: return_mx, spf, dmarc, dkim.</param>
public sealed record SenderReadiness(Guid DomainId, string Domain, bool Ready, IReadOnlyList<string> Missing,
    DateTimeOffset? CheckedAt);

public sealed record ReadinessLease(Guid TenantId, Guid DomainId, string Domain, Guid LeaseId, DirectDns Platform);

/// <summary>The DNS refresh worker's side of sender readiness.</summary>
public interface IReadinessRefreshStore
{
    Task<ReadinessLease?> ClaimReadinessAsync(CancellationToken ct);
    Task<bool> CompleteReadinessAsync(ReadinessLease lease, IReadOnlyList<string> missing, CancellationToken ct);
}

public interface ISenderReadinessStore
{
    Task<DirectDns?> ReadDirectDnsAsync(MembershipActor actor, CancellationToken ct);
    /// <returns>Null when the actor is not a current administrator of the organization.</returns>
    Task<IReadOnlyList<SenderReadiness>?> ListAsync(MembershipActor actor, CancellationToken ct);
    Task<bool> SaveAsync(MembershipActor actor, Guid domainId, IReadOnlyList<string> missing, CancellationToken ct);
}

/// <summary>Looks up what direct delivery requires in a sender domain (002-FR-040, FR-041). DKIM is proved by its own
/// publication check, which signing already needs.</summary>
public sealed class SenderReadinessService(IDnsLookup lookup, bool requireAuthenticatedData = false)
{
    /// <returns>Identifiers of the records that are not published as required; empty when all are.</returns>
    public async Task<IReadOnlyList<string>> CheckAsync(string domain, DirectDns platform, CancellationToken ct)
    {
        var records = SenderDnsRequirements.ForDirect(domain, platform.ReturnPathLabel, platform.BounceHost, platform.SpfInclude)
            .Select(DesiredDnsRecords.ForSending).ToArray();
        var checks = await Task.WhenAll(records.Select(async record =>
        {
            var result = await lookup.LookupAsync(record.Name, record.Type, ct);
            var available = result.Status != DnsLookupStatus.Unavailable && (!requireAuthenticatedData || result.Authenticated);
            var values = result.Answers.Select(x => record.Type == DnsRecordType.Mx ? x.Preference + " " + x.Value : x.Value);
            return DnsRecordStatus.Evaluate(record, new(available, available ? values.ToArray() : [],
                result.CanonicalName == record.Name ? null : result.CanonicalName));
        }));
        return records.Where((_, i) => checks[i].State != DnsRecordState.Published).Select(x => x.Id).ToArray();
    }
}

public sealed class ReadinessRefreshService(IReadinessRefreshStore store, SenderReadinessService readiness)
{
    /// <returns>False when no domain was due.</returns>
    public async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        if (await store.ClaimReadinessAsync(ct) is not { } lease) return false;
        // A result that cannot be saved is checked again when the claim expires.
        await store.CompleteReadinessAsync(lease, await readiness.CheckAsync(lease.Domain, lease.Platform, ct), ct);
        return true;
    }
}
