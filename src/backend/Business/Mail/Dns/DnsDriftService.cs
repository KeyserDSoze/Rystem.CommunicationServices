using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Business.Mail.Dns;

/// <summary>A published record that no longer is as the platform left it.</summary>
/// <param name="Observed">Only the values that concern the record.</param>
public sealed record DnsDriftFinding(string Name, DnsRecordType Type, DnsDriftState State, IReadOnlyList<string> Observed,
    DateTimeOffset Since, DateTimeOffset CheckedAt);

/// <param name="Failure">Why the latest comparison could not read the zone, or null when it could.</param>
public sealed record DnsDriftReport(IReadOnlyList<DnsDriftFinding> Findings, DnsProviderStatus? Failure, DateTimeOffset? CheckedAt);

public interface IDnsDriftStore
{
    Task<(DomainStatus Status, DnsDriftReport? Report)> ReadDriftAsync(MembershipActor actor, Guid domainId, CancellationToken ct);
}

/// <summary>One domain's published records in one zone, held by a worker for a limited time.</summary>
public sealed record DnsDriftClaim(Guid TenantId, Guid DomainId, Guid LeaseId, string DomainName, DnsStoredConnection Connection,
    bool ZoneAssigned, IReadOnlyList<DnsOwnedValue> Published);

public sealed record DnsDriftObservation(string Name, DnsRecordType Type, DnsDriftCheck Check);

public interface IDnsDriftQueue
{
    /// <returns>Null when nothing is due or the organization's provider budget is used up.</returns>
    Task<DnsDriftClaim?> ClaimDriftAsync(CancellationToken ct);
    /// <summary>Saves what was seen; each change of state is recorded once.</summary>
    Task<bool> CompleteDriftAsync(DnsDriftClaim claim, DnsProviderStatus result, IReadOnlyList<DnsDriftObservation> observations,
        CancellationToken ct);
}

/// <summary>Compares published records with the zone and public DNS on a schedule. It never writes (005-FR-023).</summary>
public sealed class DnsDriftService(IDnsDriftQueue queue, IDnsZoneProviderFactory factory, IDnsLookup lookup,
    DnsProvisioningSettings settings, IDnsCredentialProtector? protector = null)
{
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(2);

    /// <returns>False when nothing was due.</returns>
    public async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        if (!settings.Any) return false;
        if (await queue.ClaimDriftAsync(ct) is not { } claim) return false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Deadline);
        DnsProviderStatus result;
        IReadOnlyList<DnsDriftObservation> observations = [];
        try { (result, observations) = await CompareAsync(claim, deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { result = DnsProviderStatus.Unavailable; }
        await queue.CompleteDriftAsync(claim, result, observations, ct);
        return true;
    }

    private async Task<(DnsProviderStatus, IReadOnlyList<DnsDriftObservation>)> CompareAsync(DnsDriftClaim claim, CancellationToken ct)
    {
        var connection = claim.Connection.Connection;
        var opener = new DnsZoneOpener(factory, new KnownZoneAssignment(claim.ZoneAssigned), settings, protector);
        var (_, zone) = await opener.OpenAsync(connection, claim.Connection.Secret, ct);
        if (zone is null) return (DnsProviderStatus.Unauthorized, []);
        // No record type is writable: whatever happens here, nothing can be changed.
        using var bounded = factory.Bound(zone, [claim.DomainName], []);
        var records = claim.Published.GroupBy(x => new DnsRecordKey(x.Name, x.Type)).ToArray();
        var keys = records.Select(x => x.Key)
            .Concat(records.Select(x => new DnsRecordKey(x.Key.Name, DnsRecordType.Cname))).Distinct().ToArray();
        var read = await bounded.ReadAsync(keys, ct);
        if (read.Status != DnsProviderStatus.Success) return (read.Status, []);
        var sets = read.Sets.Select(x => new DnsZoneRecordSet(x.Key.Name, x.Key.Type, x.Values, x.Unmanaged)).ToArray();
        var observations = new List<DnsDriftObservation>();
        foreach (var record in records)
        {
            var answer = await lookup.LookupAsync(record.Key.Name, record.Key.Type, ct);
            var answered = answer.Status == DnsLookupStatus.Unavailable ? null : answer.Answers
                .Select(x => record.Key.Type == DnsRecordType.Mx ? x.Preference + " " + x.Value : x.Value).ToArray();
            observations.Add(new(record.Key.Name, record.Key.Type, DnsDrift.Compare(record.Key.Name, record.Key.Type,
                record.Select(x => x.Value).ToArray(), sets, answered)));
        }
        return (DnsProviderStatus.Success, observations);
    }
}
