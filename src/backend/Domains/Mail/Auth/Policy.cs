using System.Globalization;

namespace Rystem.CommunicationServices.Domains.Mail.Auth;

public enum DmarcPolicy { None, Quarantine, Reject }
public enum DmarcOutcome { None, Pass, Fail }

/// <summary>The DMARC record of a From domain (RFC 7489 6.3).</summary>
public sealed record DmarcRecord(DmarcPolicy Policy, DmarcPolicy SubdomainPolicy, bool StrictDkim, bool StrictSpf, int Percentage)
{
    public static DmarcRecord? Parse(string value)
    {
        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        var first = true;
        foreach (var part in value.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = part.IndexOf('=');
            if (equals <= 0) return null;
            var (name, text) = (part[..equals].Trim().ToLowerInvariant(), part[(equals + 1)..].Trim());
            if (first && (name != "v" || text != "DMARC1")) return null;
            first = false;
            tags.TryAdd(name, text);
        }
        if (first || !tags.TryGetValue("p", out var p) || Parsed(p) is not { } policy) return null;
        var subdomain = tags.TryGetValue("sp", out var sp) ? Parsed(sp) ?? policy : policy;
        var percentage = tags.TryGetValue("pct", out var pct) &&
            int.TryParse(pct, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number <= 100 ? number : 100;
        return new(policy, subdomain, tags.GetValueOrDefault("adkim") == "s", tags.GetValueOrDefault("aspf") == "s", percentage);
    }

    private static DmarcPolicy? Parsed(string value) => value.ToLowerInvariant() switch
    {
        "none" => DmarcPolicy.None, "quarantine" => DmarcPolicy.Quarantine, "reject" => DmarcPolicy.Reject, _ => null
    };
}

/// <param name="Applied">What the domain asks for a message that fails.</param>
public sealed record DmarcResult(DmarcOutcome Outcome, DmarcPolicy Applied);

public static class DmarcEvaluation
{
    public static bool Aligned(string from, string authenticated, bool strict, Func<string, string> organization) =>
        strict ? string.Equals(from, authenticated, StringComparison.OrdinalIgnoreCase)
            : string.Equals(organization(from), organization(authenticated), StringComparison.OrdinalIgnoreCase);

    /// <param name="spfDomain">The domain SPF passed for, or null.</param>
    /// <param name="dkimDomains">The domains of valid signatures.</param>
    /// <param name="sample">0 to 99, for the "pct" tag.</param>
    public static DmarcResult Evaluate(DmarcRecord record, string from, bool subdomain, string? spfDomain,
        IReadOnlyList<string> dkimDomains, Func<string, string> organization, int sample)
    {
        var applied = subdomain ? record.SubdomainPolicy : record.Policy;
        if (spfDomain is not null && Aligned(from, spfDomain, record.StrictSpf, organization) ||
            dkimDomains.Any(x => Aligned(from, x, record.StrictDkim, organization)))
            return new(DmarcOutcome.Pass, DmarcPolicy.None);
        if (sample >= record.Percentage) applied = applied == DmarcPolicy.Reject ? DmarcPolicy.Quarantine : DmarcPolicy.None;
        return new(DmarcOutcome.Fail, applied);
    }
}

public enum SpamDisposition { Inbox, Junk, Refuse }

public sealed record SpamSignals(SpfVerdict Spf, bool DkimPassed, bool DkimFailed, bool DmarcFailed, bool Listed,
    bool BadGreeting, bool NoReverseDns, bool RiskyAttachment, bool Blocked, bool Allowed);

public sealed record SpamJudgement(double Score, SpamDisposition Disposition);

/// <summary>A deterministic sum of rules (004-FR-023): 5 goes to Junk, 15 is refused. No learning.</summary>
public static class SpamScore
{
    public const double JunkThreshold = 5, RefuseThreshold = 15;

    /// <summary>A name that is not a host name, or our own.</summary>
    public static bool BadGreeting(string greeting, string ownHost) =>
        greeting.Equals(ownHost, StringComparison.OrdinalIgnoreCase) ||
        !greeting.StartsWith('[') && (!greeting.Contains('.') || System.Net.IPAddress.TryParse(greeting, out _));

    public static SpamJudgement Judge(SpamSignals s)
    {
        if (s.Blocked) return new(RefuseThreshold, SpamDisposition.Refuse);
        var authenticated = s.Spf == SpfVerdict.Pass || s.DkimPassed;
        // An allow list trusts a name, so only mail that proves the name may use it.
        if (s.Allowed && authenticated && !s.DmarcFailed) return new(0, SpamDisposition.Inbox);
        var score = 0.0;
        score += s.Spf switch { SpfVerdict.Fail => 2, SpfVerdict.SoftFail => 1, _ => 0 };
        if (!authenticated) score += 2;
        if (s.DkimFailed && !s.DkimPassed) score += 1;
        if (s.DmarcFailed) score += 2;
        if (s.Listed) score += 5;
        if (s.BadGreeting) score += 2;
        if (s.NoReverseDns) score += 1.5;
        if (s.RiskyAttachment) score += 5;
        return new(score, score >= RefuseThreshold ? SpamDisposition.Refuse
            : score >= JunkThreshold ? SpamDisposition.Junk : SpamDisposition.Inbox);
    }
}
