using System.Globalization;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;
using System.Text;

namespace Rystem.CommunicationServices.Domains.Mail.Imap;

/// <summary>Mailbox names of IMAP4rev1 (RFC 3501 5.1.3). Decoding is strict: one name has one encoding.</summary>
public static class ImapUtf7
{
    public static string Encode(string name)
    {
        var result = new StringBuilder(name.Length);
        for (var i = 0; i < name.Length;)
        {
            var current = name[i];
            if (IsPlain(current))
            {
                result.Append(current == '&' ? "&-" : current.ToString());
                i++;
                continue;
            }
            var end = i;
            while (end < name.Length && !IsPlain(name[end])) end++;
            var bytes = System.Text.Encoding.BigEndianUnicode.GetBytes(name[i..end]);
            result.Append('&').Append(Convert.ToBase64String(bytes).TrimEnd('=').Replace('/', ',')).Append('-');
            i = end;
        }
        return result.ToString();
    }

    public static string? Decode(string name)
    {
        var result = new StringBuilder(name.Length);
        var shifted = false;
        for (var i = 0; i < name.Length; i++)
        {
            var current = name[i];
            if (!IsPlain(current)) return null;
            if (current != '&')
            {
                result.Append(current);
                shifted = false;
                continue;
            }
            var end = name.IndexOf('-', i + 1);
            if (end < 0) return null;
            if (end == i + 1)
            {
                result.Append('&');
                shifted = false;
            }
            else
            {
                // Two shifted runs next to each other would be one run written twice.
                if (shifted || Run(name[(i + 1)..end]) is not { } run) return null;
                result.Append(run);
                shifted = true;
            }
            i = end;
        }
        return result.ToString();
    }

    private static bool IsPlain(char c) => c is >= ' ' and <= '~';

    private static string? Run(string encoded)
    {
        if (encoded.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('+' or ','))) return null;
        var padded = encoded.Replace(',', '/') + new string('=', (4 - encoded.Length % 4) % 4);
        var buffer = new byte[padded.Length];
        if (!Convert.TryFromBase64String(padded, buffer, out var length) || length == 0 || length % 2 != 0) return null;
        // Unused bits are zero.
        if (Convert.ToBase64String(buffer, 0, length) != padded) return null;
        string text;
        try { text = new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true).GetString(buffer, 0, length); }
        catch (ArgumentException) { return null; }
        return text.Any(IsPlain) ? null : text;
    }
}

/// <summary>LIST wildcards: "*" matches anything, "%" anything but the hierarchy delimiter. INBOX has no case.</summary>
public static class ImapMailboxPattern
{
    private const int MaximumPattern = 1024;

    public static bool Matches(string pattern, string name)
    {
        if (pattern.Length > MaximumPattern) return false;
        if (name == "INBOX" || name.StartsWith("INBOX/", StringComparison.Ordinal))
        {
            var slash = pattern.IndexOf('/');
            var first = slash < 0 ? pattern : pattern[..slash];
            if (first.Equals("INBOX", StringComparison.OrdinalIgnoreCase)) pattern = "INBOX" + pattern[first.Length..];
        }
        // One row of reachable name positions per pattern character: no backtracking.
        var reached = new bool[name.Length + 1];
        reached[0] = true;
        foreach (var token in pattern)
        {
            if (token is '*' or '%')
            {
                for (var i = 1; i <= name.Length; i++)
                    reached[i] |= reached[i - 1] && (token == '*' || name[i - 1] != '/');
                continue;
            }
            for (var i = name.Length; i > 0; i--) reached[i] = reached[i - 1] && name[i - 1] == token;
            reached[0] = false;
        }
        return reached[name.Length];
    }
}

/// <summary>The dates of RFC 3501: "date" in searches and "date-time" for the internal date.</summary>
public static class ImapDates
{
    public static string Format(DateTimeOffset value)
    {
        var offset = value.Offset;
        var sign = offset < TimeSpan.Zero ? '-' : '+';
        return value.ToString("dd-MMM-yyyy HH:mm:ss ", CultureInfo.InvariantCulture) + sign +
            offset.Duration().ToString("hhmm", CultureInfo.InvariantCulture);
    }

    public static DateOnly? ParseDate(string text) =>
        DateOnly.TryParseExact(text, ["d-MMM-yyyy", "dd-MMM-yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : null;

    public static DateTimeOffset? ParseDateTime(string text)
    {
        // "dd-Mon-yyyy hh:mm:ss +zzzz", the day possibly padded with a space.
        if (text.Length != 26 || text[20] != ' ' || text[21] is not ('+' or '-') ||
            !DateTime.TryParseExact(text[..20].TrimStart(), ["d-MMM-yyyy HH:mm:ss", "dd-MMM-yyyy HH:mm:ss"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ||
            !int.TryParse(text.AsSpan(22, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var hours) || hours > 14 ||
            !int.TryParse(text.AsSpan(24, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) || minutes > 59 ||
            time.Year is < 1900 or > 9000) return null;
        var offset = new TimeSpan(hours, minutes, 0);
        if (offset > TimeSpan.FromHours(14)) return null;
        return new DateTimeOffset(time, text[21] == '-' ? -offset : offset);
    }
}

/// <summary>Builds one server response so that nothing in stored data can end it early or add another: text from data
/// is either quoted, when it holds only harmless characters, or a literal with its length announced (009-FR-019).</summary>
public sealed class ImapResponse
{
    private const int MaximumQuoted = 1000;
    private readonly MemoryStream buffer = new();

    public int Length => (int)buffer.Length;

    /// <summary>Protocol syntax written by the server, never data.</summary>
    public ImapResponse Raw(string syntax)
    {
        foreach (var c in syntax)
            if (c is < ' ' or > '~') throw new ArgumentException("Protocol syntax is printable ASCII.", nameof(syntax));
        foreach (var c in syntax) buffer.WriteByte((byte)c);
        return this;
    }

    public ImapResponse String(string? value) => value is null ? Raw("NIL") : Bytes(System.Text.Encoding.UTF8.GetBytes(value));

    public ImapResponse Bytes(ReadOnlySpan<byte> value)
    {
        var quotable = value.Length <= MaximumQuoted;
        foreach (var b in value)
            if (b is < 0x20 or > 0x7e or (byte)'"' or (byte)'\\') { quotable = false; break; }
        if (quotable)
        {
            buffer.WriteByte((byte)'"');
            buffer.Write(value);
            buffer.WriteByte((byte)'"');
            return this;
        }
        Raw("{" + value.Length.ToString(CultureInfo.InvariantCulture) + "}");
        buffer.Write("\r\n"u8);
        // A literal carries any octet but NUL.
        foreach (var b in value) buffer.WriteByte(b == 0 ? (byte)' ' : b);
        return this;
    }

    public ImapResponse Mailbox(string name) => String(ImapUtf7.Encode(name));

    public ImapResponse End()
    {
        buffer.Write("\r\n"u8);
        return this;
    }

    public byte[] ToArray() => buffer.ToArray();

    public ReadOnlyMemory<byte> Written => buffer.GetBuffer().AsMemory(0, (int)buffer.Length);

    public void Clear() => buffer.SetLength(0);
}

/// <summary>Writes identifiers back as sequence sets, and cuts them into sets the store accepts.</summary>
public static class ImapSets
{
    public static string Format(IReadOnlyList<long> numbers)
    {
        var result = new StringBuilder();
        for (var i = 0; i < numbers.Count;)
        {
            var end = i;
            while (end + 1 < numbers.Count && numbers[end + 1] == numbers[end] + 1) end++;
            if (result.Length > 0) result.Append(',');
            result.Append(numbers[i].ToString(CultureInfo.InvariantCulture));
            if (end > i) result.Append(':').Append(numbers[end].ToString(CultureInfo.InvariantCulture));
            i = end + 1;
        }
        return result.ToString();
    }

    /// <summary>Sets of at most <paramref name="maximumCount"/> identifiers and the ranges a set may hold.</summary>
    public static IEnumerable<UidSet> Split(IReadOnlyList<long> numbers, int maximumCount = 5000)
    {
        var chunk = new List<long>();
        var ranges = 0;
        foreach (var number in numbers)
        {
            var extends = chunk.Count > 0 && number == chunk[^1] + 1;
            if (chunk.Count >= maximumCount || !extends && ranges >= UidSet.MaximumRanges)
            {
                yield return UidSet.Parse(Format(chunk))!;
                chunk.Clear();
                (ranges, extends) = (0, false);
            }
            if (!extends) ranges++;
            chunk.Add(number);
        }
        if (chunk.Count > 0) yield return UidSet.Parse(Format(chunk))!;
    }
}
