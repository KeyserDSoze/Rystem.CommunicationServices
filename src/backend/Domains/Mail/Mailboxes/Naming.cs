using System.Globalization;
using System.Text;

namespace Rystem.CommunicationServices.Domains.Mail.Mailboxes;

/// <summary>A mailbox or alias address (008-FR-002): ASCII, matched without case. Quoted local parts, source routing
/// forms ("%", "!") and address literals are not addresses here.</summary>
public sealed record RecipientAddress(string Local, string Domain)
{
    private const string Atext = "#$&'*+-/=?^_`{|}~.";

    public string Value => Local + "@" + Domain;

    /// <summary>The address without its "+tag", or null when it has none.</summary>
    public string? PlusBase => Local.IndexOf('+') is var plus && plus > 0 ? Local[..plus] + "@" + Domain : null;

    public static RecipientAddress? TryParse(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 254 || !value.All(char.IsAscii)) return null;
        var parts = value.ToLowerInvariant().Split('@');
        if (parts.Length != 2) return null;
        var (local, domain) = (parts[0], parts[1]);
        if (local.Length is < 1 or > 64 || local[0] == '.' || local[^1] == '.' || local.Contains("..", StringComparison.Ordinal) ||
            !local.All(x => char.IsAsciiLetterOrDigit(x) || Atext.Contains(x))) return null;
        return HostName.Normalize(domain) == domain ? new(local, domain) : null;
    }

    /// <summary>Names every receiving domain must answer (RFC 2142).</summary>
    public static bool IsReserved(string local) => local is "postmaster" or "abuse";
}

/// <summary>The folders every mailbox starts with (RFC 6154 special use).</summary>
public enum SpecialUse { None = 0, Inbox = 1, Drafts = 2, Sent = 3, Trash = 4, Junk = 5, Archive = 6 }

public static class FolderName
{
    public const char Delimiter = '/';
    public const int MaximumDepth = 10, MaximumOctets = 255;

    /// <returns>The NFC form with "INBOX" in upper case, or null when the name is refused.</returns>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        string name;
        try
        {
            // Unpaired surrogates fail here.
            name = value.Normalize(NormalizationForm.FormC);
            _ = new UTF8Encoding(false, true).GetByteCount(name);
        }
        catch (ArgumentException) { return null; }
        var segments = name.Split(Delimiter);
        if (segments.Length > MaximumDepth || Encoding.UTF8.GetByteCount(name) > MaximumOctets ||
            segments.Any(x => x.Length == 0 || x.Trim() != x || x.Any(Refused))) return null;
        if (segments[0].Equals("INBOX", StringComparison.OrdinalIgnoreCase)) segments[0] = "INBOX";
        return string.Join(Delimiter, segments);
    }

    // Controls, line separators, direction overrides and the IMAP list wildcards.
    private static bool Refused(char c) => char.IsControl(c) || c is '*' or '%' or '\u2028' or '\u2029' ||
        c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069';
}

[Flags]
public enum MessageFlags { None = 0, Seen = 1, Answered = 2, Flagged = 4, Deleted = 8, Draft = 16, All = 31 }

public static class Keywords
{
    public const int Maximum = 32, MaximumLength = 64;

    /// <returns>Distinct IMAP atoms, or null when one is refused or there are too many.</returns>
    public static string[]? Normalize(IEnumerable<string> values)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values)
        {
            if (value is null || value.Length is < 1 or > MaximumLength ||
                !value.All(c => c is > ' ' and <= '~' && !"(){%*\"\\]".Contains(c))) return null;
            if (seen.Add(value)) result.Add(value);
            if (result.Count > Maximum) return null;
        }
        return result.ToArray();
    }
}

/// <summary>An IMAP sequence set of unique identifiers, such as "1,3:5,7:*".</summary>
public sealed class UidSet
{
    public const int MaximumRanges = 1000;
    // Zero stands for "*", the largest identifier in the folder.
    private readonly List<(long From, long To)> ranges;

    private UidSet(List<(long, long)> ranges) => this.ranges = ranges;

    public static UidSet? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 16 * 1024) return null;
        var parts = text.Split(',');
        if (parts.Length > MaximumRanges) return null;
        var ranges = new List<(long, long)>(parts.Length);
        foreach (var part in parts)
        {
            var ends = part.Split(':');
            if (ends.Length > 2 || Number(ends[0]) is not { } from) return null;
            var to = ends.Length == 1 ? from : Number(ends[1]);
            if (to is null) return null;
            ranges.Add((from, to.Value));
        }
        return new(ranges);
    }

    public bool Contains(long uid, long largest) => Ranges(largest).Any(x => uid >= x.Low && uid <= x.High);

    /// <summary>The ranges in ascending order within each, "*" standing for the largest identifier.</summary>
    public IEnumerable<(long Low, long High)> Ranges(long largest) => ranges.Select(x =>
    {
        var (from, to) = (x.From == 0 ? largest : x.From, x.To == 0 ? largest : x.To);
        return (Math.Min(from, to), Math.Max(from, to));
    });

    private static long? Number(string text) => text == "*" ? 0 :
        text.Length is > 0 and <= 10 && text.All(char.IsAsciiDigit) &&
        long.Parse(text, CultureInfo.InvariantCulture) is var value and >= 1 and <= uint.MaxValue ? value : null;
}

public static class Quota
{
    public static bool Fits(long used, long count, long addBytes, long addCount, long limitBytes, long limitCount) =>
        addBytes <= limitBytes && used <= limitBytes - addBytes && addCount <= limitCount && count <= limitCount - addCount;
}
