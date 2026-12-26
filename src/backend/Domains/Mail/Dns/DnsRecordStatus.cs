using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Domains.Mail.Dns;

public enum DnsRecordState { Published, Missing, Different, Conflict, Unavailable, NotConfigured }

public enum DnsRecordReason
{
    None, NotFound, ValueMismatch, MultipleRecords, CnameConflict, NameDoubled, QuotedValue, DnsUnavailable,
    NotConfigured, SpfIncludeMissing, SpfInvalid, SpfRedirect, SpfTooManyLookups, SpfAllowsAll, DmarcInvalid,
    ChangedOutside, KeyRevoked
}

/// <summary>What the trusted resolver answered for one record. Values are whole TXT strings.</summary>
public sealed record DnsObservation(bool Available, IReadOnlyList<string> Values, string? AliasTarget = null);

/// <param name="Observed">Only values relevant to the record, bounded.</param>
/// <param name="Suggested">The value to publish instead of an existing record.</param>
public sealed record DnsRecordCheck(DnsRecordState State, DnsRecordReason Reason, IReadOnlyList<string> Observed,
    string? Suggested = null);

public static class DnsRecordStatus
{
    public const int MaximumObserved = 5;
    public const int MaximumObservedLength = 1000;

    /// <param name="doubled">The answer at the name with the zone appended twice, when it was asked.</param>
    public static DnsRecordCheck Evaluate(DesiredDnsRecord record, DnsObservation observed, DnsObservation? doubled = null)
    {
        if (!observed.Available) return new(DnsRecordState.Unavailable, DnsRecordReason.DnsUnavailable, []);
        var relevant = Relevant(record, observed.Values);
        if (record.Value is null)
            return Result(DnsRecordState.NotConfigured, DnsRecordReason.NotConfigured, relevant);
        // Proofs and keys are read at their exact name; SPF and DMARC are followed, as receivers follow them.
        var follows = record.Purpose is DnsPurpose.Spf or DnsPurpose.Dmarc;
        if (observed.AliasTarget is { } target)
        {
            if (follows && Compare(record, relevant) is { State: DnsRecordState.Published } published) return published;
            return Result(DnsRecordState.Conflict, DnsRecordReason.CnameConflict, [target]);
        }
        var check = Compare(record, relevant);
        if (check.State == DnsRecordState.Missing && doubled is { Available: true } &&
            Relevant(record, doubled.Values) is { Count: > 0 } misplaced)
            return Result(DnsRecordState.Missing, DnsRecordReason.NameDoubled, misplaced);
        return check;
    }

    private static DnsRecordCheck Compare(DesiredDnsRecord record, IReadOnlyList<string> values)
    {
        var expected = record.Value!;
        var unquoted = values.Where(x => !Quoted(x)).ToArray();
        DnsRecordCheck Missing() => unquoted.Length < values.Count
            ? Result(DnsRecordState.Different, DnsRecordReason.QuotedValue, values)
            : Result(DnsRecordState.Missing, DnsRecordReason.NotFound, []);
        switch (record.Purpose)
        {
            case DnsPurpose.Ownership:
                if (unquoted.Contains(expected, StringComparer.Ordinal))
                    return Result(DnsRecordState.Published, DnsRecordReason.None, values);
                return unquoted.Length > 0 ? Result(DnsRecordState.Different, DnsRecordReason.ValueMismatch, values) : Missing();
            case DnsPurpose.Dkim:
                if (values.Count > 1) return Result(DnsRecordState.Conflict, DnsRecordReason.MultipleRecords, values);
                if (values.Count == 0) return Missing();
                return values[0] == expected ? Result(DnsRecordState.Published, DnsRecordReason.None, values)
                    : Result(DnsRecordState.Different, Quoted(values[0]) ? DnsRecordReason.QuotedValue : DnsRecordReason.ValueMismatch, values);
            case DnsPurpose.ClientDiscovery:
                if (values.Count == 0) return Missing();
                if (!values.Any(x => SameService(x, expected)))
                    return Result(DnsRecordState.Different, DnsRecordReason.ValueMismatch, values);
                return values.All(x => SameService(x, expected))
                    ? Result(DnsRecordState.Published, DnsRecordReason.None, values)
                    : Result(DnsRecordState.Conflict, DnsRecordReason.MultipleRecords, values);
            case DnsPurpose.ReturnPath or DnsPurpose.Inbound:
                // Any preference will do, but no other host may take the mail.
                var exchange = Exchange(expected);
                if (values.Count == 0) return Missing();
                if (!values.Any(x => Exchange(x) == exchange))
                    return Result(DnsRecordState.Different, DnsRecordReason.ValueMismatch, values);
                return values.All(x => Exchange(x) == exchange)
                    ? Result(DnsRecordState.Published, DnsRecordReason.None, values)
                    : Result(DnsRecordState.Conflict, DnsRecordReason.MultipleRecords, values);
            case DnsPurpose.Spf:
                var spf = SpfRecord.Assess(unquoted, record.SpfInclude!);
                return spf.State switch
                {
                    SpfState.Missing => Missing(),
                    SpfState.Satisfied => Result(DnsRecordState.Published, DnsRecordReason.None, unquoted),
                    _ => Result(Person(spf.State) ? DnsRecordState.Conflict : DnsRecordState.Different, Reason(spf.State),
                        unquoted, spf.Proposal)
                };
            default:
                if (unquoted.Length == 0) return Missing();
                if (unquoted.Length > 1) return Result(DnsRecordState.Conflict, DnsRecordReason.MultipleRecords, unquoted);
                return ValidDmarc(unquoted[0]) ? Result(DnsRecordState.Published, DnsRecordReason.None, unquoted)
                    : Result(DnsRecordState.Different, DnsRecordReason.DmarcInvalid, unquoted);
        }
    }

    private static bool Person(SpfState state) => state is SpfState.Multiple or SpfState.Redirect or SpfState.TooManyLookups;

    internal static DnsRecordReason Reason(SpfState state) => state switch
    {
        SpfState.Mergeable => DnsRecordReason.SpfIncludeMissing,
        SpfState.AllowsAll => DnsRecordReason.SpfAllowsAll,
        SpfState.Multiple => DnsRecordReason.MultipleRecords,
        SpfState.Redirect => DnsRecordReason.SpfRedirect,
        SpfState.TooManyLookups => DnsRecordReason.SpfTooManyLookups,
        _ => DnsRecordReason.SpfInvalid
    };

    internal static bool IsDmarc(string value) => PublicationDiagnostics.Dmarc([value]).Status != "missing";

    internal static bool ValidDmarc(string value) =>
        PublicationDiagnostics.Dmarc([value]) is { Status: "present", Policy: not null };

    // Only what concerns this record is compared and shown: never the other TXT values of the name.
    private static IReadOnlyList<string> Relevant(DesiredDnsRecord record, IReadOnlyList<string> values) =>
        record.Purpose is DnsPurpose.Dkim or DnsPurpose.ReturnPath or DnsPurpose.Inbound or DnsPurpose.ClientDiscovery ? values : values.Where(value =>
        {
            var text = Quoted(value) ? value[1..^1] : value;
            return record.Purpose switch
            {
                DnsPurpose.Ownership => text.StartsWith("rystem-verification=", StringComparison.Ordinal) || text == record.Value,
                DnsPurpose.Spf => SpfRecord.IsSpf(text),
                _ => IsDmarc(text)
            };
        }).ToArray();

    /// <summary>"priority weight port target": the same port on the same host, whatever the order among them.</summary>
    internal static bool SameService(string first, string second)
    {
        static string? Endpoint(string value) => value.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [_, _, var port, var host]
            ? port + " " + host.TrimEnd('.').ToLowerInvariant() : null;
        return Endpoint(first) is { } one && one == Endpoint(second);
    }

    // "10 host" as an MX answer is written.
    private static string Exchange(string value) => value[(value.LastIndexOf(' ') + 1)..].TrimEnd('.').ToLowerInvariant();

    private static bool Quoted(string value) => value.Length >= 2 && value[0] == '"' && value[^1] == '"';

    private static DnsRecordCheck Result(DnsRecordState state, DnsRecordReason reason, IReadOnlyList<string> observed,
        string? suggested = null) => new(state, reason, observed.Take(MaximumObserved).Select(x =>
            x.Length <= MaximumObservedLength ? x : x[..MaximumObservedLength]).ToArray(), suggested);
}
