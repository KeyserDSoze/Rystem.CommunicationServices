using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Business.Mail.Dns;

public enum DnsPlanOutcome
{
    Success, Disabled, Forbidden, NotFound, Throttled, Invalid, ZoneUnrelated, ZoneNotAssigned, DomainUnavailable,
    ConnectionUnusable, ProviderUnavailable, Blocked, Expired
}

public sealed record DnsPlanResult(DnsPlanOutcome Outcome, DnsPlan? Plan = null);
public sealed record DnsSubmitResult(DnsPlanOutcome Outcome, DnsOperation? Operation = null, bool Created = false);

/// <summary>Preview, then explicit apply (005-FR-012). Nothing is written here: a worker applies the operation.</summary>
public sealed class DnsPlanService(DnsRecordsService records, IDnsConnectionStore connections, IDnsOperationStore store,
    DnsZoneOpener opener, IDnsLookup lookup, IDkimKeyStore keys, DnsRecordsSettings recordSettings,
    DnsProvisioningSettings settings)
{
    public async Task<DnsPlanResult> PreviewAsync(MembershipActor actor, Guid domainId, Guid connectionId, CancellationToken ct)
    {
        if (!settings.AzureDns) return new(DnsPlanOutcome.Disabled);
        var composed = await records.ReadAsync(actor, domainId, ct);
        if (composed.View is not { } view) return new(Outcome(composed.Status));
        var domain = view.Domain;
        if (!domain.Enabled || !domain.PolicyAllowed) return new(DnsPlanOutcome.DomainUnavailable);
        var (status, stored) = await connections.ReadAsync(actor, connectionId, ct);
        if (stored is null) return new(Outcome(status));
        var connection = stored.Connection;
        if (connection.Status != DnsConnectionStatus.Active) return new(DnsPlanOutcome.ConnectionUnusable);
        if (!AtOrBelow(domain.Name, connection.ZoneName)) return new(DnsPlanOutcome.ZoneUnrelated);
        (status, _) = await connections.BeginAsync(actor, 2, ct);
        if (status != DomainStatus.Success) return new(Outcome(status));
        var (access, zone) = await opener.OpenAsync(connection, stored.Secret, ct);
        if (zone is null) return new(access switch
        {
            DnsAccessStatus.NotAssigned => DnsPlanOutcome.ZoneNotAssigned,
            DnsAccessStatus.Disabled => DnsPlanOutcome.Disabled,
            _ => DnsPlanOutcome.ConnectionUnusable
        });
        using var bounded = opener.Bound(zone, domain.Name, connection.Types);
        var info = await bounded.CheckAccessAsync(ct);
        if (info.Status != DnsProviderStatus.Success) return new(Failure(info.Status));
        var desired = view.Records.Select(x => x.Record).ToArray();
        var owned = await OwnedAsync(actor, domainId, view, connection, ct);
        if (owned is null) return new(DnsPlanOutcome.Forbidden);

        var names = desired.Select(x => x.Name).Concat(owned.Select(x => x.Name)).Distinct().ToArray();
        var delegations = names.SelectMany(name => Cuts(name, connection.ZoneName)).Distinct()
            .Select(name => new DnsRecordKey(name, DnsRecordType.Ns)).ToArray();
        var wanted = desired.Select(x => new DnsRecordKey(x.Name, x.Type))
            .Concat(owned.Select(x => new DnsRecordKey(x.Name, x.Type)))
            .Concat(names.Select(x => new DnsRecordKey(x, DnsRecordType.Cname)))
            .Concat(delegations).Distinct().ToArray();
        var read = await bounded.ReadAsync(wanted, ct);
        if (read.Status != DnsProviderStatus.Success) return new(Failure(read.Status));

        var sets = read.Sets.Where(x => x.Key.Type != DnsRecordType.Ns)
            .Select(x => new DnsZoneRecordSet(x.Key.Name, x.Key.Type, x.Values, x.Unmanaged)).ToArray();
        var writable = desired.Where(x => connection.Types.Contains(x.Type)).ToArray();
        var planned = DnsPlanner.Plan(writable, sets, owned);
        var changes = planned.Select(change =>
        {
            var record = writable.FirstOrDefault(x => x.Name == change.Name && x.Type == change.Type &&
                (change.Kind == DnsChangeKind.Remove ? false : Matches(x, change, sets)));
            var values = sets.Where(x => x.Name == change.Name && x.Type == change.Type).SelectMany(x => x.Values).ToArray();
            var current = record is null ? change.Remove
                : DnsRecordStatus.Evaluate(record, new(true, values)).Observed;
            return new DnsPlannedChange(Guid.NewGuid(), record?.Purpose ?? PurposeOf(change.Name, change.Type), change.Name,
                change.Type, change.Kind, record?.Ttl ?? DesiredDnsRecord.DefaultTtl, change.Add, change.Remove, current,
                change.RequiresApproval, change.Reason, DnsFingerprint.Of(read.Sets, change.Name, change.Type));
        }).ToList();
        // Consent did not cover these types: they stay manual.
        changes.AddRange(desired.Except(writable).Select(x => new DnsPlannedChange(Guid.NewGuid(), x.Purpose, x.Name, x.Type,
            DnsChangeKind.Manual, x.Ttl, [], [], [], false, DnsRecordReason.None, DnsFingerprint.Of(read.Sets, x.Name, x.Type))));

        var blocked = read.Sets.Any(x => x.Key.Type == DnsRecordType.Ns) ? DnsPlanBlock.Delegated
            : await NameServersAsync(connection.ZoneName, info.NameServers, ct);
        var (saved, plan) = await store.SavePlanAsync(actor, domainId, connectionId, changes, blocked, ct);
        return plan is null ? new(Outcome(saved)) : new(DnsPlanOutcome.Success, plan);
    }

    /// <param name="approved">The changes to existing values the administrator accepted one by one.</param>
    public async Task<DnsSubmitResult> ApplyAsync(MembershipActor actor, Guid domainId, Guid planId,
        IReadOnlyList<Guid> approved, CancellationToken ct)
    {
        if (!settings.AzureDns) return new(DnsPlanOutcome.Disabled);
        var (status, plan, existing) = await store.ReadPlanAsync(actor, domainId, planId, ct);
        if (plan is null) return new(Outcome(status));
        if (existing is not null) return new(DnsPlanOutcome.Success, existing);
        if (plan.Blocked is not null) return new(DnsPlanOutcome.Blocked);
        var writes = plan.Changes.Where(x => x.Writes).ToArray();
        if (approved.Except(writes.Where(x => x.RequiresApproval).Select(x => x.Id)).Any()) return new(DnsPlanOutcome.Invalid);
        var selected = writes.Where(x => !x.RequiresApproval || approved.Contains(x.Id)).Select(x => x.Id).ToArray();
        if (selected.Length == 0) return new(DnsPlanOutcome.Invalid);

        var (found, stored) = await connections.ReadAsync(actor, plan.ConnectionId, ct);
        if (stored is null) return new(Outcome(found));
        if (stored.Connection.Status != DnsConnectionStatus.Active) return new(DnsPlanOutcome.ConnectionUnusable);
        // The assignment of the zone and the credential are re-checked now; the worker checks again.
        var (access, zone) = await opener.OpenAsync(stored.Connection, stored.Secret, ct);
        zone?.Dispose();
        if (zone is null) return new(access == DnsAccessStatus.NotAssigned ? DnsPlanOutcome.ZoneNotAssigned : DnsPlanOutcome.ConnectionUnusable);

        var (submitted, operation) = await store.SubmitAsync(actor, domainId, planId, selected, ct);
        return submitted switch
        {
            DnsSubmitStatus.Accepted => new(DnsPlanOutcome.Success, operation, true),
            DnsSubmitStatus.Existing => new(DnsPlanOutcome.Success, operation),
            DnsSubmitStatus.Expired => new(DnsPlanOutcome.Expired),
            DnsSubmitStatus.Forbidden => new(DnsPlanOutcome.Forbidden),
            _ => new(DnsPlanOutcome.NotFound)
        };
    }

    public async Task<(DnsPlanOutcome Outcome, IReadOnlyList<DnsOperation>? Operations)> ListAsync(MembershipActor actor,
        Guid domainId, CancellationToken ct)
    {
        var (status, operations) = await store.ListAsync(actor, domainId, ct);
        return (Outcome(status), operations);
    }

    // Only what the platform wrote for this domain, and only when the domain is fully usable.
    private async Task<IReadOnlyList<DnsOwnedValue>?> OwnedAsync(MembershipActor actor, Guid domainId, DomainDnsView view,
        DnsConnection connection, CancellationToken ct)
    {
        if (view.Domain is not { Claimed: true, Verified: true }) return [];
        var owned = await store.ReadOwnedAsync(actor.TenantId, domainId, connection.ZoneResource, ct);
        IReadOnlySet<string> revoked = new HashSet<string>();
        if (recordSettings.DkimEnabled)
        {
            var listed = await keys.ListAsync(actor, domainId, ct);
            if (listed.Keys is null) return null;
            revoked = listed.Keys.Where(x => x.Status == "revoked").Select(x => x.TxtName).ToHashSet();
        }
        // A DKIM key is removed only once it is revoked, whatever else changed.
        return owned.Where(x => connection.Types.Contains(x.Type) && AtOrBelow(x.Name, view.Domain.Name) &&
            (!x.Name.Contains("._domainkey.", StringComparison.Ordinal) || revoked.Contains(x.Name))).ToArray();
    }

    private async Task<DnsPlanBlock?> NameServersAsync(string zone, IReadOnlyList<string> provider, CancellationToken ct)
    {
        var answer = await lookup.LookupAsync(zone, DnsRecordType.Ns, ct);
        if (answer.Status != DnsLookupStatus.Ok || provider.Count == 0) return DnsPlanBlock.NameServersUnverified;
        static string Host(string name) => name.TrimEnd('.').ToLowerInvariant();
        var expected = provider.Select(Host).ToHashSet();
        return answer.Answers.All(x => expected.Contains(Host(x.Value))) ? null : DnsPlanBlock.NameServersMismatch;
    }

    // Names between a record and the zone where the zone may hand over to other servers.
    private static IEnumerable<string> Cuts(string name, string zone)
    {
        for (var current = name; current != zone && current.EndsWith("." + zone, StringComparison.Ordinal);
            current = current[(current.IndexOf('.') + 1)..])
            yield return current;
    }

    // Several desired records can share a name and type only for different purposes (SPF and ownership never do).
    private static bool Matches(DesiredDnsRecord record, DnsPlanChange change, IReadOnlyList<DnsZoneRecordSet> sets) =>
        change.Add.Count == 0 || change.Add.Contains(record.Value) || record.Purpose == DnsPurpose.Spf;

    private static DnsPurpose PurposeOf(string name, DnsRecordType type) =>
        name.Contains("._domainkey.", StringComparison.Ordinal) ? DnsPurpose.Dkim
        : name.StartsWith("_dmarc.", StringComparison.Ordinal) ? DnsPurpose.Dmarc
        : name.StartsWith("_rystem-verification.", StringComparison.Ordinal) ? DnsPurpose.Ownership : DnsPurpose.Spf;

    private static bool AtOrBelow(string name, string parent) =>
        name == parent || name.EndsWith("." + parent, StringComparison.Ordinal);

    private static DnsPlanOutcome Failure(DnsProviderStatus status) =>
        status is DnsProviderStatus.Unauthorized or DnsProviderStatus.ZoneNotFound
            ? DnsPlanOutcome.ConnectionUnusable : DnsPlanOutcome.ProviderUnavailable;

    private static DnsPlanOutcome Outcome(DomainStatus status) => status switch
    {
        DomainStatus.Success => DnsPlanOutcome.Success,
        DomainStatus.Forbidden => DnsPlanOutcome.Forbidden,
        DomainStatus.NotFound => DnsPlanOutcome.NotFound,
        DomainStatus.Throttled => DnsPlanOutcome.Throttled,
        DomainStatus.Conflict => DnsPlanOutcome.DomainUnavailable,
        _ => DnsPlanOutcome.Invalid
    };
}
