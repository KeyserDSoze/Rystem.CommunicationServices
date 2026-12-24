using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Rystem.CommunicationServices.Domains.Mail.Dns;

public enum SpfState { Missing, Satisfied, Mergeable, AllowsAll, Multiple, Redirect, TooManyLookups, Invalid }

/// <param name="Proposal">The single record to publish instead, when one can be proposed safely.</param>
public sealed record SpfAssessment(SpfState State, string? Proposal = null);

/// <summary>Reads and merges SPF records (RFC 7208). Nested includes are not evaluated.</summary>
public static class SpfRecord
{
    public const int MaximumLookups = 10;
    private const string Version = "v=spf1";

    /// <summary>A modifier has no qualifier and its name ends with '='.</summary>
    private sealed record Term(string Text, char Qualifier, string Name, string Argument)
    {
        public bool Modifier => Name.EndsWith('=');
        public bool Includes(string host) => Name == "include" && Argument.TrimEnd('.').Equals(host, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSpf(string value) => value.Equals(Version, StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith(Version + " ", StringComparison.OrdinalIgnoreCase);

    /// <summary>The host of an include mechanism as an administrator may paste it, or null.</summary>
    public static string? IncludeHost(string? value)
    {
        var host = value?.Trim() ?? "";
        if (host.StartsWith("include:", StringComparison.OrdinalIgnoreCase)) host = host[8..];
        if (host.EndsWith('.')) host = host[..^1];
        var labels = host.Split('.');
        return host.Length <= 253 && labels.Length >= 2 && labels.All(label => label.Length is > 0 and <= 63 &&
                label[0] != '-' && label[^1] != '-' && label.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) &&
            !labels[^1].All(char.IsAsciiDigit) ? host.ToLowerInvariant() : null;
    }

    public static string Default(string include) => $"{Version} include:{include} ~all";

    public static SpfAssessment Assess(IReadOnlyList<string> records, string include)
    {
        var published = records.Where(IsSpf).ToArray();
        if (published.Length == 0) return new(SpfState.Missing, Default(include));
        var parsed = published.Select(Parse).ToArray();
        if (parsed.Length > 1) return new(SpfState.Multiple, Combine(parsed, include));
        if (parsed[0] is not { } terms) return new(SpfState.Invalid);
        var all = terms.FindIndex(x => x.Name == "all");
        if (all >= 0 && terms[all].Qualifier == '+')
        {
            var safer = terms.Where(x => !x.Includes(include)).Select(x => x.Name == "all" ? All('~') : x).ToList();
            return new(SpfState.AllowsAll, Proposal(Insert(safer, include)));
        }
        if (terms.Take(all < 0 ? terms.Count : all).Any(x => x.Qualifier == '+' && x.Includes(include)))
            return new(Lookups(terms) > MaximumLookups ? SpfState.TooManyLookups : SpfState.Satisfied);
        if (all < 0 && terms.Any(x => x.Name == "redirect=")) return new(SpfState.Redirect);
        var merged = Proposal(Insert(terms.Where(x => !x.Includes(include)).ToList(), include));
        return merged is null ? new(SpfState.TooManyLookups) : new(SpfState.Mergeable, merged);
    }

    // One record with every sender of all of them; only "-all" everywhere stays strict.
    private static string? Combine(IReadOnlyList<List<Term>?> records, string include)
    {
        var terms = new List<Term>();
        var strict = true;
        foreach (var record in records)
        {
            if (record is null || record.Any(x => x.Name == "redirect=")) return null;
            strict &= record.Any(x => x.Name == "all" && x.Qualifier == '-');
            terms.AddRange(record.Where(x => !x.Modifier && x.Name != "all" && !x.Includes(include)));
        }
        var union = terms.DistinctBy(x => x.Text.TrimStart('+').ToLowerInvariant()).ToList();
        union.Add(All(strict ? '-' : '~'));
        return Proposal(Insert(union, include));
    }

    private static Term All(char qualifier) => new(qualifier + "all", qualifier, "all", "");

    // Mechanisms after "all" are never evaluated, and modifiers stay last.
    private static List<Term> Insert(List<Term> terms, string include)
    {
        var at = terms.FindIndex(x => x.Name == "all");
        if (at < 0) at = terms.FindIndex(x => x.Modifier);
        terms.Insert(at < 0 ? terms.Count : at, new("include:" + include, '+', "include", include));
        return terms;
    }

    private static string? Proposal(List<Term> terms) =>
        Lookups(terms) > MaximumLookups ? null : Version + " " + string.Join(' ', terms.Select(x => x.Text));

    private static int Lookups(IEnumerable<Term> terms) =>
        terms.Count(x => x.Name is "include" or "a" or "mx" or "ptr" or "exists" or "redirect=");

    private static List<Term>? Parse(string record)
    {
        var terms = new List<Term>();
        foreach (var text in record[Version.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (text.Any(c => c is < '!' or > '~')) return null;
            var equals = text.IndexOf('=');
            var separator = text.IndexOfAny([':', '/']);
            if (equals >= 0 && (separator < 0 || equals < separator))
            {
                var modifier = text[..equals];
                if (modifier.Length == 0 || !char.IsAsciiLetter(modifier[0]) ||
                    modifier.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))) return null;
                terms.Add(new(text, '+', modifier.ToLowerInvariant() + "=", text[(equals + 1)..]));
                continue;
            }
            var qualified = text[0] is '+' or '-' or '~' or '?';
            var mechanism = qualified ? text[1..] : text;
            var end = mechanism.IndexOfAny([':', '/']);
            var name = (end < 0 ? mechanism : mechanism[..end]).ToLowerInvariant();
            var rest = end < 0 ? "" : mechanism[end..];
            var argument = rest.StartsWith(':') ? rest[1..] : "";
            var valid = name switch
            {
                "all" => rest.Length == 0,
                "include" or "exists" => argument.Length > 0,
                "ptr" => rest.Length == 0 || argument.Length > 0 && !argument.Contains('/'),
                "a" or "mx" => rest.Length == 0 || rest[0] == '/' && Prefixes(rest[1..]) ||
                    argument.Length > 0 && argument[0] != '/' && (argument.IndexOf('/') is var slash && slash < 0 || Prefixes(argument[(slash + 1)..])),
                "ip4" => Network(argument, AddressFamily.InterNetwork, 32),
                "ip6" => Network(argument, AddressFamily.InterNetworkV6, 128),
                _ => false
            };
            if (!valid) return null;
            terms.Add(new(text, qualified ? text[0] : '+', name, argument));
        }
        return terms;
    }

    // "24", "/64" or "24//64": an IPv4 length, an IPv6 length or both.
    private static bool Prefixes(string value)
    {
        var parts = value.Split("//");
        if (value.StartsWith('/')) return Length(value[1..], 128);
        return parts.Length <= 2 && Length(parts[0], 32) && (parts.Length == 1 || Length(parts[1], 128));
    }

    private static bool Length(string value, int maximum) =>
        value.Length is > 0 and <= 3 && value.All(char.IsAsciiDigit) && int.Parse(value, CultureInfo.InvariantCulture) <= maximum;

    private static bool Network(string value, AddressFamily family, int maximum)
    {
        var parts = value.Split('/');
        return parts.Length <= 2 && IPAddress.TryParse(parts[0], out var address) && address.AddressFamily == family &&
            (family != AddressFamily.InterNetwork || parts[0].Count(c => c == '.') == 3) &&
            (parts.Length == 1 || Length(parts[1], maximum));
    }
}
