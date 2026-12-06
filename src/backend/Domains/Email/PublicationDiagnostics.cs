namespace Rystem.CommunicationServices.Domains.Email;

public sealed record SpfPublication(string Status);
public sealed record DmarcPublication(string Status, string? Policy = null,
    string? DkimAlignment = null, string? SpfAlignment = null, string? TestMode = null);

// Publication summaries, not authentication results or complete RFC grammar validation.
public static class PublicationDiagnostics
{
    public static SpfPublication Spf(IReadOnlyList<string>? records)
    {
        if (records is null) return new("unavailable");
        var selected = records.Where(record => record.Equals("v=spf1", StringComparison.OrdinalIgnoreCase) ||
            record.StartsWith("v=spf1 ", StringComparison.OrdinalIgnoreCase)).Take(2).Count();
        return new(selected switch { 0 => "missing", 1 => "present", _ => "multiple" });
    }

    private static bool IsDmarcVersion(string tag)
    {
        var separator = tag.IndexOf('=');
        return separator > 0 && tag[..separator].Trim() == "v" && tag[(separator + 1)..].Trim() == "DMARC1";
    }

    public static DmarcPublication Dmarc(IReadOnlyList<string>? records)
    {
        if (records is null) return new("unavailable");
        var selected = records.Where(record => IsDmarcVersion(record.Split(';', 2)[0])).Take(2).ToArray();
        if (selected.Length == 0) return new("missing");
        if (selected.Length != 1) return new("multiple");
        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        var parts = selected[0].Split(';');
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i].Trim();
            if (part.Length == 0 && i == parts.Length - 1) continue;
            var separator = part.IndexOf('=');
            if (separator <= 0) return new("malformed");
            var name = part[..separator].Trim();
            var value = part[(separator + 1)..].Trim();
            if (name.Length == 0 || !char.IsAsciiLetter(name[0]) ||
                name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') ||
                !tags.TryAdd(name, value)) return new("malformed");
        }
        var p = tags.GetValueOrDefault("p");
        var dkim = tags.GetValueOrDefault("adkim", "r");
        var spf = tags.GetValueOrDefault("aspf", "r");
        var test = tags.GetValueOrDefault("t", "n");
        if ((p is not null && p is not ("none" or "quarantine" or "reject")) ||
            dkim is not ("r" or "s") || spf is not ("r" or "s") || test is not ("y" or "n"))
            return new("malformed");
        // Missing p is reported as absent, not an effective assessment policy.
        return new("present", p, dkim, spf, test);
    }
}
