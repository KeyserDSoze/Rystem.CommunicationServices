namespace Rystem.CommunicationServices.Domains.Mail;

/// <summary>What the resolver said about the MX records of a recipient domain.</summary>
public enum MxLookup { Found, NoData, NoSuchName, Unavailable }
public enum MxPlanStatus { Hosts, NullMx, NoSuchDomain, Unavailable }

/// <summary>Which hosts receive mail for a domain, and in which order (RFC 5321 §5.1, RFC 7505).</summary>
/// <param name="Implicit">No MX record exists, so the domain itself is the only host.</param>
public sealed record MxPlan(MxPlanStatus Status, IReadOnlyList<string> Hosts, bool Implicit)
{
    public const int MaximumHosts = 5;
    public const int MaximumAddresses = 10;

    /// <param name="random">A value from 0 to the argument, exclusive: equal preferences are shuffled.</param>
    public static MxPlan Create(string domain, MxLookup lookup, IReadOnlyList<(int Preference, string Host)> records,
        Func<int, int> random)
    {
        switch (lookup)
        {
            case MxLookup.NoData: return new(MxPlanStatus.Hosts, [domain], true);
            case MxLookup.NoSuchName: return new(MxPlanStatus.NoSuchDomain, [], false);
            case MxLookup.Found when records.Count > 0: break;
            default: return new(MxPlanStatus.Unavailable, [], false);
        }
        var hosts = records.Select(x => (x.Preference, Host: x.Host.TrimEnd('.').ToLowerInvariant()))
            .Where(x => x.Host.Length > 0).ToArray();
        // Only the null MX was published: the domain says it takes no mail.
        if (hosts.Length == 0) return new(MxPlanStatus.NullMx, [], false);
        var ordered = hosts.Select(x => (x.Preference, x.Host, Tie: random(int.MaxValue)))
            .OrderBy(x => x.Preference).ThenBy(x => x.Tie)
            .Select(x => x.Host).Distinct().Take(MaximumHosts).ToArray();
        return new(MxPlanStatus.Hosts, ordered, false);
    }
}
