using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Business.Mail.Dns;

public enum DnsPlanOutcome
{
    Success, Disabled, Forbidden, NotFound, Throttled, Invalid, ZoneUnrelated, ZoneNotAssigned, DomainUnavailable,
    ConnectionUnusable, ProviderUnavailable, Blocked, Expired, NotReversible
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
        if (!settings.Any) return new(DnsPlanOutcome.Disabled);
        var composed = await records.ReadAsync(actor, domainId, ct);
        if (composed.View is not { } view) return new(Outcome(composed.Status));
        var domain = view.Domain;
        if (!domain.Enabled || !domain.PolicyAllowed) return new(DnsPlanOutcome.DomainUnavailable);
        var (status, stored) = await connections.ReadAsync(actor, connectionId, ct);
        if (stored is null) return new(Outcome(status));
        var connection = stored.Connection;
        if (connection.Status != DnsConnectionStatus.Active) return new(DnsPlanOutcome.ConnectionUnusable);
        if (!AtOrBelow(domain.Name, connection.ZoneName)) return new(DnsPlanOutcome.ZoneUnrelated);
        var owned = await OwnedAsync(actor, domainId, view, connection, ct);
        if (owned is null) return new(DnsPlanOutcome.Forbidden);
        var desired = view.Records.Select(x => x.Record).ToArray();
        var targets = desired.Select(x => new DnsRecordKey(x.Name, x.Type))
            .Concat(owned.Select(x => new DnsRecordKey(x.Name, x.Type))).ToArray();

        return await SaveAsync(actor, view, stored, targets, null, read =>
        {
            var sets = Zone(read);
            var writable = desired.Where(x => connection.Types.Contains(x.Type)).ToArray();
            var changes = DnsPlanner.Plan(writable, sets, owned).Select(change =>
            {
                var record = writable.FirstOrDefault(x => x.Name == change.Name && x.Type == change.Type &&
                    (change.Kind == DnsChangeKind.Remove ? false : Matches(x, change, sets)));
                var values = Values(sets, change.Name, change.Type);
                var current = record is null ? change.Remove
                    : DnsRecordStatus.Evaluate(record, new(true, values)).Observed;
                return new DnsPlannedChange(Guid.NewGuid(), record?.Purpose ?? DnsPlanner.PurposeOf(change.Name, change.Type), change.Name,
                    change.Type, change.Kind, record?.Ttl ?? DesiredDnsRecord.DefaultTtl, change.Add, change.Remove, current,
                    change.RequiresApproval, change.Reason, DnsFingerprint.Of(read, change.Name, change.Type));
            }).ToList();
            // Consent did not cover these types: they stay manual.
            changes.AddRange(desired.Except(writable).Select(x => new DnsPlannedChange(Guid.NewGuid(), x.Purpose, x.Name, x.Type,
                DnsChangeKind.Manual, x.Ttl, [], [], [], false, DnsRecordReason.None, DnsFingerprint.Of(read, x.Name, x.Type))));
            return changes;
        }, ct);
    }

    /// <summary>A preview that undoes what an operation did, applied like any other plan (005-FR-022).</summary>
    public async Task<DnsPlanResult> PreviewRollbackAsync(MembershipActor actor, Guid domainId, Guid operationId, CancellationToken ct)
    {
        if (!settings.Any) return new(DnsPlanOutcome.Disabled);
        var composed = await records.ReadAsync(actor, domainId, ct);
        if (composed.View is not { } view) return new(Outcome(composed.Status));
        var domain = view.Domain;
        if (!domain.Enabled || !domain.PolicyAllowed) return new(DnsPlanOutcome.DomainUnavailable);
        var (status, operation, planned) = await store.ReadOperationAsync(actor, domainId, operationId, ct);
        if (operation is null || planned is null) return new(Outcome(status));
        var applied = operation.Results.Where(x => x.State == DnsChangeState.Applied).ToArray();
        // Undoing an undo is a normal preview, not another rollback.
        if (operation.RollbackOf is not null || operation.CompletedAt is null || applied.Length == 0)
            return new(DnsPlanOutcome.NotReversible);
        var (found, stored) = await connections.ReadAsync(actor, operation.ConnectionId, ct);
        if (stored is null) return new(Outcome(found));
        if (stored.Connection.Status != DnsConnectionStatus.Active) stored = await SameZoneAsync(actor, stored.Connection, ct);
        if (stored is null) return new(DnsPlanOutcome.ConnectionUnusable);
        var connection = stored.Connection;
        if (!AtOrBelow(domain.Name, connection.ZoneName)) return new(DnsPlanOutcome.ZoneUnrelated);

        var originals = planned.ToDictionary(x => x.Id);
        if (!(domain.Claimed && domain.Verified) && applied.Any(x => originals[x.ChangeId].Purpose != DnsPurpose.Ownership))
            return new(DnsPlanOutcome.DomainUnavailable);
        var owned = await store.ReadOwnedAsync(actor.TenantId, domainId, connection.ZoneResource, ct);
        var entries = applied.Select(x => new DnsAppliedChange(x.Name, x.Type, originals[x.ChangeId].Purpose, x.Added, x.Removed,
            x.Released ?? [])).ToArray();

        return await SaveAsync(actor, view, stored, entries.Select(x => new DnsRecordKey(x.Name, x.Type)).ToArray(), operation.Id,
            read =>
            {
                var sets = Zone(read);
                return DnsPlanner.Rollback(entries, sets, owned).Select((change, i) =>
                {
                    var writable = connection.Types.Contains(change.Type) && AtOrBelow(change.Name, domain.Name);
                    return new DnsPlannedChange(Guid.NewGuid(), entries[i].Purpose, change.Name, change.Type,
                        writable ? change.Kind : DnsChangeKind.Manual, originals[applied[i].ChangeId].Ttl,
                        writable ? change.Add : [], writable ? change.Remove : [],
                        DnsPlanner.Competing(entries[i].Purpose, change.Type, Values(sets, change.Name, change.Type))
                            .Take(DnsRecordStatus.MaximumObserved).ToArray(),
                        writable && change.RequiresApproval, change.Reason, DnsFingerprint.Of(read, change.Name, change.Type),
                        change.Owned);
                }).ToList();
            }, ct);
    }

    // Opens the zone, reads only what the plan concerns, and saves it with whatever forbids applying it.
    private async Task<DnsPlanResult> SaveAsync(MembershipActor actor, DomainDnsView view, DnsStoredConnection stored,
        IReadOnlyList<DnsRecordKey> targets, Guid? rollbackOf,
        Func<IReadOnlyList<DnsRecordSet>, IReadOnlyList<DnsPlannedChange>> plan, CancellationToken ct)
    {
        var connection = stored.Connection;
        var domain = view.Domain;
        var (status, _) = await connections.BeginAsync(actor, 2, ct);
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

        var names = targets.Select(x => x.Name).Distinct().ToArray();
        var delegations = names.SelectMany(name => Cuts(name, connection.ZoneName)).Distinct()
            .Select(name => new DnsRecordKey(name, DnsRecordType.Ns)).ToArray();
        var wanted = targets.Concat(names.Select(x => new DnsRecordKey(x, DnsRecordType.Cname)))
            .Concat(delegations).Distinct().ToArray();
        var read = await bounded.ReadAsync(wanted, ct);
        if (read.Status != DnsProviderStatus.Success) return new(Failure(read.Status));

        var changes = plan(read.Sets);
        var blocked = read.Sets.Any(x => x.Key.Type == DnsRecordType.Ns) ? DnsPlanBlock.Delegated
            : await NameServersAsync(connection.ZoneName, info.NameServers, ct);
        var (saved, result) = await store.SavePlanAsync(actor, domain.Id, connection.Id, changes, blocked, rollbackOf, ct);
        return result is null ? new(Outcome(saved)) : new(DnsPlanOutcome.Success, result);
    }

    // A connection replaced since the operation still manages the same zone.
    private async Task<DnsStoredConnection?> SameZoneAsync(MembershipActor actor, DnsConnection revoked, CancellationToken ct)
    {
        var (_, listed) = await connections.ListAsync(actor, ct);
        var successor = listed?.FirstOrDefault(x => x.Status == DnsConnectionStatus.Active &&
            x.ZoneResource.Equals(revoked.ZoneResource, StringComparison.OrdinalIgnoreCase));
        return successor is null ? null : (await connections.ReadAsync(actor, successor.Id, ct)).Stored;
    }

    private static DnsZoneRecordSet[] Zone(IReadOnlyList<DnsRecordSet> read) => read.Where(x => x.Key.Type != DnsRecordType.Ns)
        .Select(x => new DnsZoneRecordSet(x.Key.Name, x.Key.Type, x.Values, x.Unmanaged)).ToArray();

    private static string[] Values(IReadOnlyList<DnsZoneRecordSet> sets, string name, DnsRecordType type) =>
        sets.Where(x => x.Name == name && x.Type == type).SelectMany(x => x.Values).ToArray();

    /// <param name="approved">The changes to existing values the administrator accepted one by one.</param>
    public async Task<DnsSubmitResult> ApplyAsync(MembershipActor actor, Guid domainId, Guid planId,
        IReadOnlyList<Guid> approved, CancellationToken ct)
    {
        if (!settings.Any) return new(DnsPlanOutcome.Disabled);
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
