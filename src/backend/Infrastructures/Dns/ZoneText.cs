using System.Text;
using System.Text.RegularExpressions;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Infrastructures.Dns;

/// <summary>Record values as the providers write them.</summary>
internal static partial class ZoneText
{
    [GeneratedRegex(@"\A[a-z0-9_-]{1,63}(\.[a-z0-9_-]{1,63})+\z")]
    private static partial Regex Domain();

    /// <returns>The lower-case zone name, or null when the text is not one.</returns>
    public static string? Zone(string value)
    {
        var zone = value.ToLowerInvariant();
        return zone.Length <= 253 && Domain().IsMatch(zone) ? zone : null;
    }

    public static string Name(string value) => value.TrimEnd('.').ToLowerInvariant();

    public static string Mx(string preference, string exchange) => $"{preference} {Name(exchange)}";

    /// <summary>"priority weight port target" as one value; a value in another shape is kept as written.</summary>
    public static string Srv(string value) => value.Split(' ', StringSplitOptions.RemoveEmptyEntries) is
        [var priority, var weight, var port, var target] ? $"{priority} {weight} {port} {Name(target)}" : value;

    public static bool Holds(IEnumerable<string> values, DnsRecordType type, string value) =>
        values.Contains(value, DnsPlanner.Comparer(type));

    /// <summary>TXT as quoted character-strings of at most 255 bytes.</summary>
    /// <param name="radix">The base of <c>\nnn</c> for bytes outside printable ASCII, or null to send them as they are.</param>
    public static string Quote(string value, int? radix)
    {
        var text = new StringBuilder("\"");
        var length = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (length + rune.Utf8SequenceLength > 255)
            {
                text.Append("\" \"");
                length = 0;
            }
            length += rune.Utf8SequenceLength;
            if (rune.Value is '"' or '\\') text.Append('\\').Append((char)rune.Value);
            else if (radix is { } numbering && rune.Value is < 0x20 or > 0x7E)
                foreach (var octet in Encoding.UTF8.GetBytes(rune.ToString()))
                    text.Append('\\').Append(Convert.ToString(octet, numbering).PadLeft(3, '0'));
            else text.Append(rune.ToString());
        }
        return text.Append('"').ToString();
    }

    /// <summary>The value of quoted character-strings; text that is not quoted is the value itself.</summary>
    public static string Unquote(string content, int radix)
    {
        if (!content.StartsWith('"')) return content;
        var bytes = new List<byte>(content.Length);
        var quoted = false;
        for (var i = 0; i < content.Length; i++)
        {
            if (content[i] == '"') quoted = !quoted;
            else if (!quoted) continue;
            else if (content[i] == '\\' && i + 3 < content.Length && content.AsSpan(i + 1, 3).IndexOfAnyExceptInRange('0', '9') < 0)
            {
                bytes.Add(Convert.ToByte(content.Substring(i + 1, 3), radix));
                i += 3;
            }
            else
            {
                if (content[i] == '\\' && i + 1 < content.Length) i++;
                var length = char.IsHighSurrogate(content[i]) && i + 1 < content.Length ? 2 : 1;
                bytes.AddRange(Encoding.UTF8.GetBytes(content.Substring(i, length)));
                i += length - 1;
            }
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }
}
