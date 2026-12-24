namespace Rystem.CommunicationServices.Domains.Mail.Dns;

/// <summary>The values at one name and type in a zone. Unmanaged sets are aliases, proxies or routing policies.</summary>
public sealed record DnsZoneRecordSet(string Name, DnsRecordType Type, IReadOnlyList<string> Values, bool Unmanaged = false);

/// <summary>A value the platform created.</summary>
public sealed record DnsOwnedValue(string Name, DnsRecordType Type, string Value);

public enum DnsChangeKind { Create, AddValue, Satisfied, Replace, Remove, Manual, Blocked }

public sealed record DnsPlanChange(string Name, DnsRecordType Type, DnsChangeKind Kind, IReadOnlyList<string> Add,
    IReadOnlyList<string> Remove, bool RequiresApproval = false, DnsRecordReason Reason = DnsRecordReason.None);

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
                plan.Add(new(value.Name, value.Type, DnsChangeKind.Remove, [], [value.Value], value.Type == DnsRecordType.Mx));
        return plan;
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
            if (values.Contains(value, StringComparer.OrdinalIgnoreCase)) return Result(DnsChangeKind.Satisfied);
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
