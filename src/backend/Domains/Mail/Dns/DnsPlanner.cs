namespace Rystem.CommunicationServices.Domains.Mail.Dns;

/// <summary>The values at one name and type in a zone. Unmanaged sets are aliases, proxies or routing policies.</summary>
public sealed record DnsZoneRecordSet(string Name, DnsRecordType Type, IReadOnlyList<string> Values, bool Unmanaged = false);

/// <summary>A value the platform created.</summary>
public sealed record DnsOwnedValue(string Name, DnsRecordType Type, string Value);

/// <summary>A change an earlier operation made and the zone confirmed.</summary>
/// <param name="Released">The removed values that were the platform's own.</param>
public sealed record DnsAppliedChange(string Name, DnsRecordType Type, DnsPurpose Purpose, IReadOnlyList<string> Added,
    IReadOnlyList<string> Removed, IReadOnlyList<string> Released);

public enum DnsChangeKind { Create, AddValue, Satisfied, Replace, Remove, Manual, Blocked }

public sealed record DnsPlanChange(string Name, DnsRecordType Type, DnsChangeKind Kind, IReadOnlyList<string> Add,
    IReadOnlyList<string> Remove, bool RequiresApproval = false, DnsRecordReason Reason = DnsRecordReason.None,
    IReadOnlyList<string>? Owned = null);

/// <summary>The conflict rules of specification 005. MX values are written "preference exchange".</summary>
public static class DnsPlanner
{
    public static IReadOnlyList<DnsPlanChange> Plan(IReadOnlyList<DesiredDnsRecord> desired,
        IReadOnlyList<DnsZoneRecordSet> zone, IReadOnlyList<DnsOwnedValue> owned)
    {
        var plan = desired.Select(record => Change(record, zone)).ToList();
        // Only what the platform wrote is ever removed, and only when nothing is asked at that name any more.
        foreach (var value in owned.Where(x => !desired.Any(d => d.Name == x.Name && d.Type == x.Type)))
            if (zone.Any(x => x.Name == value.Name && x.Type == value.Type && !x.Unmanaged && x.Values.Contains(value.Value, StringComparer.Ordinal)))
                plan.Add(new(value.Name, value.Type, DnsChangeKind.Remove, [], [value.Value], Redirects(value.Type)));
        return plan;
    }

    /// <summary>Undoes what an operation changed (005-FR-022): only where the zone still holds what the platform
    /// wrote. One result per change, in order.</summary>
    public static IReadOnlyList<DnsPlanChange> Rollback(IReadOnlyList<DnsAppliedChange> applied,
        IReadOnlyList<DnsZoneRecordSet> zone, IReadOnlyList<DnsOwnedValue> owned) =>
        applied.Select(change => Undo(change, zone, owned)).ToList();

    /// <summary>The values at a name and type that can take each other's place: for SPF and DMARC only those
    /// records, so that unrelated TXT values never count.</summary>
    public static string[] Competing(DnsPurpose purpose, DnsRecordType type, IEnumerable<string> values) =>
        type != DnsRecordType.Txt ? values.ToArray() : purpose switch
        {
            DnsPurpose.Spf => values.Where(SpfRecord.IsSpf).ToArray(),
            DnsPurpose.Dmarc => values.Where(DnsRecordStatus.IsDmarc).ToArray(),
            _ => values.ToArray()
        };

    /// <summary>What a record the platform wrote is for, told by where it stands.</summary>
    public static DnsPurpose PurposeOf(string name, DnsRecordType type) =>
        name.Contains("._domainkey.", StringComparison.Ordinal) ? DnsPurpose.Dkim
        : name.StartsWith("_dmarc.", StringComparison.Ordinal) ? DnsPurpose.Dmarc
        : name.StartsWith("_rystem-verification.", StringComparison.Ordinal) ? DnsPurpose.Ownership
        : type == DnsRecordType.Srv ? DnsPurpose.ClientDiscovery
        // Besides the ownership, key and policy names, only the return path has a mail server.
        : type == DnsRecordType.Mx ? DnsPurpose.ReturnPath : DnsPurpose.Spf;

    public static StringComparer Comparer(DnsRecordType type) =>
        type is DnsRecordType.Mx or DnsRecordType.Srv ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    // Changing where mail or mail programs go always needs approval.
    private static bool Redirects(DnsRecordType type) => type is DnsRecordType.Mx or DnsRecordType.Srv;

    private static DnsPlanChange Undo(DnsAppliedChange change, IReadOnlyList<DnsZoneRecordSet> zone,
        IReadOnlyList<DnsOwnedValue> owned)
    {
        var comparer = Comparer(change.Type);
        DnsPlanChange Result(DnsChangeKind kind, DnsRecordReason reason = DnsRecordReason.None, IReadOnlyList<string>? add = null,
            IReadOnlyList<string>? remove = null, bool approval = false) =>
            new(change.Name, change.Type, kind, add ?? [], remove ?? [], approval, reason,
                (add ?? []).Where(x => change.Released.Contains(x, comparer)).ToArray());
        DnsPlanChange Changed() => Result(DnsChangeKind.Blocked, DnsRecordReason.ChangedOutside);

        var named = zone.Where(x => x.Name == change.Name).ToArray();
        if (change.Type != DnsRecordType.Cname && named.Any(x => x.Type == DnsRecordType.Cname))
            return Result(DnsChangeKind.Blocked, DnsRecordReason.CnameConflict);
        var sets = named.Where(x => x.Type == change.Type).ToArray();
        if (sets.Any(x => x.Unmanaged)) return Changed();
        var values = sets.SelectMany(x => x.Values).ToArray();
        var competing = Competing(change.Purpose, change.Type, values);
        var written = change.Added.Except(change.Removed, comparer).ToArray();
        var prior = change.Removed.Except(change.Added, comparer).ToArray();
        var present = values.Where(x => written.Contains(x, comparer)).ToArray();
        bool Ours() => present.All(x => owned.Any(o => o.Name == change.Name && o.Type == change.Type && comparer.Equals(o.Value, x)));

        if (prior.Length == 0)
        {
            if (present.Length == 0) return competing.Length == 0 || written.Length == 0 ? Result(DnsChangeKind.Satisfied) : Changed();
            return Ours() ? Result(DnsChangeKind.Remove, remove: present, approval: Redirects(change.Type)) : Changed();
        }
        if (written.Length > 0)
        {
            // The prior values come back only if the platform's are exactly what stands in their place.
            if (present.Length == 0 && Same(competing, prior)) return Result(DnsChangeKind.Satisfied);
            return Same(competing, written) && Ours()
                ? Result(DnsChangeKind.Replace, add: prior, remove: present, approval: true) : Changed();
        }
        var missing = prior.Where(x => !values.Contains(x, comparer)).ToArray();
        if (missing.Length == 0) return Result(DnsChangeKind.Satisfied);
        // The platform only ever removes a signing key that was revoked: it is not published again.
        if (change.Purpose == DnsPurpose.Dkim) return Result(DnsChangeKind.Blocked, DnsRecordReason.KeyRevoked);
        if (change.Purpose != DnsPurpose.Ownership && competing.Length > 0) return Changed();
        return Result(values.Length == 0 ? DnsChangeKind.Create : DnsChangeKind.AddValue, add: missing,
            approval: Redirects(change.Type));

        bool Same(string[] first, string[] second) => first.Length == second.Length && first.All(x => second.Contains(x, comparer));
    }

    private static DnsPlanChange Change(DesiredDnsRecord record, IReadOnlyList<DnsZoneRecordSet> zone)
    {
        DnsPlanChange Result(DnsChangeKind kind, DnsRecordReason reason = DnsRecordReason.None, string[]? add = null,
            IReadOnlyList<string>? remove = null, bool approval = false) =>
            new(record.Name, record.Type, kind, add ?? [], remove ?? [], approval, reason);

        if (record.Value is not { } value) return Result(DnsChangeKind.Manual, DnsRecordReason.NotConfigured);
        var named = zone.Where(x => x.Name == record.Name).ToArray();
        if (record.Type != DnsRecordType.Cname && named.Any(x => x.Type == DnsRecordType.Cname) ||
            record.Type == DnsRecordType.Cname && named.Any(x => x.Type != DnsRecordType.Cname))
            return Result(DnsChangeKind.Blocked, DnsRecordReason.CnameConflict);
        var sets = named.Where(x => x.Type == record.Type).ToArray();
        if (sets.Any(x => x.Unmanaged)) return Result(DnsChangeKind.Blocked);
        var values = sets.SelectMany(x => x.Values).ToArray();
        DnsPlanChange Add() => Result(values.Length == 0 ? DnsChangeKind.Create : DnsChangeKind.AddValue, add: [value]);

        if (record.Type == DnsRecordType.Mx)
        {
            // An inbound domain may not keep another exchanger beside this one.
            if (values.Contains(value, StringComparer.OrdinalIgnoreCase) && (record.Purpose != DnsPurpose.Inbound || values.Length == 1))
                return Result(DnsChangeKind.Satisfied);
            return values.Length == 0 ? Add() : Result(DnsChangeKind.Replace, add: [value], remove: values, approval: true);
        }
        if (record.Type == DnsRecordType.Srv)
        {
            // Another server at the same name could receive the passwords of mail programs: replacing it is approved.
            if (values.Any(x => DnsRecordStatus.SameService(x, value))) return Result(DnsChangeKind.Satisfied);
            return values.Length == 0 ? Add() : Result(DnsChangeKind.Replace, add: [value], remove: values, approval: true);
        }
        switch (record.Purpose)
        {
            case DnsPurpose.Spf:
                var spf = SpfRecord.Assess(values, record.SpfInclude!);
                return spf.State switch
                {
                    SpfState.Satisfied => Result(DnsChangeKind.Satisfied),
                    SpfState.Missing => Add(),
                    SpfState.Mergeable or SpfState.AllowsAll when spf.Proposal is not null => Result(DnsChangeKind.Replace,
                        DnsRecordStatus.Reason(spf.State), [spf.Proposal], values.Where(SpfRecord.IsSpf).ToArray(), true),
                    _ => Result(DnsChangeKind.Manual, DnsRecordStatus.Reason(spf.State))
                };
            case DnsPurpose.Dmarc:
                var policies = values.Where(DnsRecordStatus.IsDmarc).ToArray();
                if (policies.Length == 0) return Add();
                return policies.Length == 1 && DnsRecordStatus.ValidDmarc(policies[0])
                    ? Result(DnsChangeKind.Satisfied) : Result(DnsChangeKind.Manual, DnsRecordReason.DmarcInvalid);
            case DnsPurpose.Dkim:
                if (values.Length == 0) return Add();
                return values is [var only] && only == value
                    ? Result(DnsChangeKind.Satisfied) : Result(DnsChangeKind.Blocked, DnsRecordReason.ValueMismatch);
            default:
                return values.Contains(value, StringComparer.Ordinal) ? Result(DnsChangeKind.Satisfied) : Add();
        }
    }
}
