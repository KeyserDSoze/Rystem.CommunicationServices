using System.Globalization;

namespace Rystem.CommunicationServices.Domains.Email;

/// <summary>Conservative admission filter; actual ownership still requires DNS proof.</summary>
public sealed class DomainAdmissionPolicy(bool allowTestDomains = false)
{
    private static readonly Lazy<Rules> Snapshot = new(Load);

    public bool IsAllowed(string? name)
    {
        var canonical = DomainName.Normalize(name);
        if (canonical is null) return false;
        var labels = canonical.Split('.');
        var root = labels[^1];
        if (root is "test" or "example") return allowTestDomains;
        if (root is "arpa" or "onion" or "local" or "localhost" or "invalid" or "internal" or "alt" or "home") return false;
        if (canonical is "example.com" or "example.net" or "example.org" ||
            canonical.EndsWith(".example.com", StringComparison.Ordinal) ||
            canonical.EndsWith(".example.net", StringComparison.Ordinal) ||
            canonical.EndsWith(".example.org", StringComparison.Ordinal)) return false;
        if (!Snapshot.Value.Roots.Contains(root)) return false;
        return labels.Length > SuffixLength(labels);
    }

    /// <summary>The domain someone registered, where DNS services usually keep the zone: the public suffix and one label.</summary>
    public string RegistrableDomain(string name)
    {
        var labels = name.Split('.');
        var length = SuffixLength(labels) + 1;
        return length >= labels.Length ? name : string.Join('.', labels[^length..]);
    }

    private static int SuffixLength(string[] labels)
    {
        var rules = Snapshot.Value;
        var suffixLength = 1;
        var exceptionLength = 0;
        for (var i = 0; i < labels.Length; i++)
        {
            var tail = string.Join(".", labels, i, labels.Length - i);
            var count = labels.Length - i;
            if (rules.Exceptions.Contains(tail)) exceptionLength = Math.Max(exceptionLength, count);
            if (rules.Exact.Contains(tail)) suffixLength = Math.Max(suffixLength, count);
            if (i > 0 && rules.Wildcards.Contains(tail)) suffixLength = Math.Max(suffixLength, count + 1);
        }
        return exceptionLength > 0 ? exceptionLength - 1 : suffixLength;
    }

    public void ValidateSnapshot() => _ = Snapshot.Value;

    private sealed class Rules
    {
        public HashSet<string> Roots { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Exact { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Wildcards { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Exceptions { get; } = new(StringComparer.Ordinal);
    }

    private static Rules Load()
    {
        using var stream = typeof(DomainAdmissionPolicy).Assembly.GetManifestResourceStream("Rystem.PublicSuffixList")
            ?? throw new InvalidOperationException("Public suffix snapshot missing.");
        using var reader = new StreamReader(stream);
        var rules = new Rules();
        var idn = new IdnMapping { UseStd3AsciiRules = true };
        var section = 0;
        var privateEnded = false;
        while (reader.ReadLine() is { } line)
        {
            line = line.Trim();
            if (line == "// ===BEGIN ICANN DOMAINS===") { section = 1; continue; }
            if (line == "// ===END ICANN DOMAINS===") { section = 0; continue; }
            if (line == "// ===BEGIN PRIVATE DOMAINS===") { section = 2; continue; }
            if (line == "// ===END PRIVATE DOMAINS===") { section = 0; privateEnded = true; continue; }
            if (section == 0 || line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal)) continue;
            var target = rules.Exact;
            if (line.StartsWith("!", StringComparison.Ordinal))
            {
                target = rules.Exceptions;
                line = line[1..];
            }
            else if (line.StartsWith("*.", StringComparison.Ordinal))
            {
                target = rules.Wildcards;
                line = line[2..];
            }
            // PSL includes IDN rules; normalize to the same ASCII representation as registrations.
            var rule = idn.GetAscii(line).ToLowerInvariant();
            target.Add(rule);
            if (section == 1) rules.Roots.Add(rule.Split('.')[^1]);
        }
        if (!privateEnded || rules.Roots.Count < 1000 || rules.Exact.Count < 5000 ||
            !rules.Exact.Contains("co.uk") || !rules.Exact.Contains("blogspot.com"))
            throw new InvalidOperationException("Public suffix snapshot incomplete.");
        return rules;
    }
}
