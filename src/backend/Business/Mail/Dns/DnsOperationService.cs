using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Business.Mail.Dns;

/// <summary>Applies one claimed operation: re-read, write only what is unchanged since the preview, read again, and
/// report what is confirmed (005-AC-08, 10, 11).</summary>
public sealed class DnsOperationService(IDnsOperationQueue queue, IDnsZoneProviderFactory factory,
    DnsProvisioningSettings settings, DomainAdmissionPolicy policy, IDnsCredentialProtector? protector = null)
{
    // Shorter than the lease, so a live worker never loses its operation to another.
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(4);

    /// <returns>False when there was nothing to do.</returns>
    public async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        if (!settings.AzureDns) return false;
        if (await queue.ClaimAsync(ct) is not { } claim) return false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Deadline);
        var results = await ApplyAsync(claim, deadline.Token);
        await queue.CompleteAsync(claim, State(results), results, ct);
        return true;
    }

    private async Task<IReadOnlyList<DnsChangeOutcome>> ApplyAsync(DnsOperationClaim claim, CancellationToken ct)
    {
        var changes = claim.Changes;
        DnsChangeOutcome Outcome(DnsPlannedChange change, DnsChangeState state) =>
            new(change.Id, change.Name, change.Type, state, change.Add, change.Remove);
        IReadOnlyList<DnsChangeOutcome> All(DnsChangeState state) => changes.Select(x => Outcome(x, state)).ToArray();

        var connection = claim.Connection.Connection;
        // What allowed the preview must still hold.
        if (connection.Status != DnsConnectionStatus.Active || !claim.DomainEnabled || !policy.IsAllowed(claim.DomainName) ||
            !claim.DomainVerified && changes.Any(x => x.Purpose != DnsPurpose.Ownership))
            return All(claim.Recovering ? DnsChangeState.Uncertain : DnsChangeState.Cancelled);
        var opener = new DnsZoneOpener(factory, new Assigned(claim.ZoneAssigned), settings, protector);
        var (_, zone) = await opener.OpenAsync(connection, claim.Connection.Secret, ct);
        if (zone is null) return All(claim.Recovering ? DnsChangeState.Uncertain : DnsChangeState.Cancelled);
        using var bounded = opener.Bound(zone, claim.DomainName, connection.Types);
        var keys = changes.SelectMany(x => new[] { new DnsRecordKey(x.Name, x.Type), new DnsRecordKey(x.Name, DnsRecordType.Cname) })
            .Distinct().ToArray();

        var written = false;
        try
        {
            var before = await bounded.ReadAsync(keys, ct);
            if (before.Status != DnsProviderStatus.Success)
                return All(claim.Recovering ? DnsChangeState.Uncertain : DnsChangeState.Failed);
            if (claim.Recovering)
                // Never replayed: the zone shows what the earlier attempt did.
                return changes.Select(x => Outcome(x, Present(before.Sets, x) ? DnsChangeState.Applied
                    : DnsFingerprint.Of(before.Sets, x.Name, x.Type) == x.Fingerprint ? DnsChangeState.Failed
                    : DnsChangeState.Uncertain)).ToArray();

            var current = changes.Where(x => DnsFingerprint.Of(before.Sets, x.Name, x.Type) == x.Fingerprint).ToArray();
            written = current.Length > 0;
            var applied = written ? await bounded.ApplyAsync(current.Select(x => new DnsSetChange(new(x.Name, x.Type), x.Ttl,
                x.Add, x.Remove, before.Sets.FirstOrDefault(set => set.Key == new DnsRecordKey(x.Name, x.Type)))).ToArray(), ct)
                : new([]);
            var statuses = current.Select((x, i) => (x.Id, applied.Changes[i].Status)).ToDictionary(x => x.Id, x => x.Status);
            var after = written ? await bounded.ReadAsync(keys, ct) : before;
            return changes.Select(change =>
            {
                if (!statuses.TryGetValue(change.Id, out var status)) return Outcome(change, DnsChangeState.Conflict);
                var confirmed = after.Status == DnsProviderStatus.Success && Present(after.Sets, change);
                return Outcome(change, status switch
                {
                    DnsProviderStatus.Success or DnsProviderStatus.Uncertain =>
                        confirmed ? DnsChangeState.Applied : DnsChangeState.Uncertain,
                    DnsProviderStatus.Conflict => DnsChangeState.Conflict,
                    _ => DnsChangeState.Failed
                });
            }).ToArray();
        }
        catch (OperationCanceledException)
        {
            return All(written || claim.Recovering ? DnsChangeState.Uncertain : DnsChangeState.Failed);
        }
    }

    private static bool Present(IReadOnlyList<DnsRecordSet> sets, DnsPlannedChange change)
    {
        var values = sets.FirstOrDefault(x => x.Key == new DnsRecordKey(change.Name, change.Type))?.Values ?? [];
        var comparer = change.Type == DnsRecordType.Mx ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        return change.Add.All(x => values.Contains(x, comparer)) &&
            change.Remove.Except(change.Add, comparer).All(x => !values.Contains(x, comparer));
    }

    private static DnsOperationState State(IReadOnlyList<DnsChangeOutcome> results)
    {
        bool Any(DnsChangeState state) => results.Any(x => x.State == state);
        if (results.All(x => x.State == DnsChangeState.Applied)) return DnsOperationState.Applied;
        if (Any(DnsChangeState.Applied)) return DnsOperationState.PartiallyApplied;
        if (Any(DnsChangeState.Uncertain)) return DnsOperationState.Uncertain;
        if (Any(DnsChangeState.Conflict)) return DnsOperationState.Conflict;
        return Any(DnsChangeState.Failed) ? DnsOperationState.Failed : DnsOperationState.Cancelled;
    }

    private sealed class Assigned(bool assigned) : IDnsZoneGrants
    {
        public Task<bool> IsAssignedAsync(Guid tenantId, string zoneResource, CancellationToken ct) => Task.FromResult(assigned);
    }
}
