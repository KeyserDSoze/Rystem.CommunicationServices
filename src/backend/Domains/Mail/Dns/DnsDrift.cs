namespace Rystem.CommunicationServices.Domains.Mail.Dns;

/// <summary>How a record the platform published compares with what the zone and public DNS hold now.</summary>
public enum DnsDriftState { Ok, Missing, Changed, NotPublished }

/// <param name="State">Null when the zone holds the record and public DNS gave no reliable answer.</param>
/// <param name="Observed">Only the values that concern the record.</param>
public sealed record DnsDriftCheck(DnsDriftState? State, IReadOnlyList<string> Observed);

public static class DnsDrift
{
    /// <param name="published">The values the platform wrote at this name and type.</param>
    /// <param name="answered">What public DNS answers there, or null when it does not answer reliably.</param>
    public static DnsDriftCheck Compare(string name, DnsRecordType type, IReadOnlyList<string> published,
        IReadOnlyList<DnsZoneRecordSet> zone, IReadOnlyList<string>? answered)
    {
        var comparer = DnsPlanner.Comparer(type);
        var named = zone.Where(x => x.Name == name).ToArray();
        DnsDriftCheck Result(DnsDriftState? state, IEnumerable<string> observed) => new(state, observed
            .Take(DnsRecordStatus.MaximumObserved).Select(x => x.Length <= DnsRecordStatus.MaximumObservedLength
                ? x : x[..DnsRecordStatus.MaximumObservedLength]).ToArray());
        if (type != DnsRecordType.Cname && named.FirstOrDefault(x => x.Type == DnsRecordType.Cname) is { } alias)
            return Result(DnsDriftState.Changed, alias.Values);
        var sets = named.Where(x => x.Type == type).ToArray();
        var purpose = DnsPlanner.PurposeOf(name, type);
        var competing = DnsPlanner.Competing(purpose, type, sets.SelectMany(x => x.Values));
        if (sets.Any(x => x.Unmanaged)) return Result(DnsDriftState.Changed, competing);
        if (!competing.Any(x => published.Contains(x, comparer)))
            return Result(competing.Length == 0 ? DnsDriftState.Missing : DnsDriftState.Changed, competing);
        // Another proof may stand beside ours; a second SPF, policy, key or mail server changes what receivers do.
        if (purpose != DnsPurpose.Ownership && competing.Any(x => !published.Contains(x, comparer)))
            return Result(DnsDriftState.Changed, competing);
        return Result(answered is null ? null
            : answered.Any(x => published.Contains(x, comparer)) ? DnsDriftState.Ok : DnsDriftState.NotPublished, competing);
    }
}
