using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Rystem.CommunicationServices.Domains.Mail.Smtp;

/// <param name="Offset">Where the field starts in the block; the length includes folding and the last CR LF.</param>
public sealed record HeaderField(string Name, int Offset, int Length, string Value)
{
    public override string ToString() => "HeaderField [redacted]";
}

/// <summary>The trace side of delivery (RFC 5321 4.4, RFC 8601): reading the top header of a received message and
/// writing what this server adds to it (004-FR-018, FR-028).</summary>
public static class TraceHeaders
{
    public const int MaximumReceived = 100;

    public static IReadOnlyList<HeaderField> Fields(ReadOnlySpan<byte> block)
    {
        var fields = new List<HeaderField>();
        var offset = 0;
        while (offset < block.Length)
        {
            var end = offset;
            // A field goes on through every line that begins with white space.
            while (true)
            {
                var newline = block[end..].IndexOf("\r\n"u8);
                end = newline < 0 ? block.Length : end + newline + 2;
                if (end >= block.Length || block[end] is not ((byte)' ' or (byte)'\t')) break;
            }
            var field = block[offset..end];
            if (field.StartsWith("\r\n"u8)) break;
            var colon = field.IndexOf((byte)':');
            if (colon > 0 && field[..colon].IndexOfAnyExceptInRange((byte)'!', (byte)'~') < 0)
                fields.Add(new(Encoding.ASCII.GetString(field[..colon]), offset, field.Length,
                    Encoding.Latin1.GetString(field[(colon + 1)..]).Replace("\r\n", "", StringComparison.Ordinal).Trim()));
            offset = end;
        }
        return fields;
    }

    /// <summary>More hops than any real path, or a message already delivered to one of the recipients.</summary>
    public static bool Loops(IReadOnlyList<HeaderField> fields, IReadOnlyCollection<string> recipients) =>
        fields.Count(x => Is(x, "Received")) > MaximumReceived ||
        fields.Any(x => Is(x, "Delivered-To") && recipients.Contains(x.Value.Trim('<', '>', ' '), StringComparer.OrdinalIgnoreCase));

    /// <summary>An "Authentication-Results" field that speaks in our name: only this server may write one.</summary>
    public static bool ClaimsAuthority(HeaderField field, string authorityId)
    {
        if (!Is(field, "Authentication-Results")) return false;
        var value = field.Value.AsSpan().TrimStart();
        // Comments may come before the identifier.
        while (value.Length > 0 && value[0] == '(')
        {
            var depth = 0;
            var i = 0;
            for (; i < value.Length; i++)
            {
                if (value[i] == '\\') i++;
                else if (value[i] == '(') depth++;
                else if (value[i] == ')' && --depth == 0) break;
            }
            value = i < value.Length ? value[(i + 1)..].TrimStart() : [];
        }
        var id = value.TrimStart('"');
        var end = id.IndexOfAny("\"; \t(");
        if (end >= 0) id = id[..end];
        return id.TrimEnd('.').Equals(authorityId, StringComparison.OrdinalIgnoreCase);
    }

    public static string ReturnPath(string sender) => "Return-Path: <" + (Printable(sender) ? sender : "") + ">\r\n";

    public static string Received(string greeting, IPAddress client, string host, bool secured, string id, DateTimeOffset now)
    {
        if (client.IsIPv4MappedToIPv6) client = client.MapToIPv4();
        var address = client.AddressFamily == AddressFamily.InterNetworkV6 ? "IPv6:" + client : client.ToString();
        // The greeting is whatever the client chose to say.
        var name = greeting.Length is > 0 and <= 253 && greeting.All(x => char.IsAsciiLetterOrDigit(x) || x is '.' or '-' or '_' or ':' or '[' or ']')
            ? greeting : "unknown";
        return $"Received: from {name} ([{address}])\r\n\tby {host} with {(secured ? "ESMTPS" : "ESMTP")} id {id};\r\n" +
            $"\t{now.ToUniversalTime().ToString("ddd, dd MMM yyyy HH:mm:ss '+0000'", CultureInfo.InvariantCulture)}\r\n";
    }

    public static string AuthenticationResults(string host, string spf, string? spfDomain, string dkim,
        IReadOnlyList<string> dkimDomains, string dmarc, string? fromDomain)
    {
        var results = new List<string> { "spf=" + spf + (Printable(spfDomain) ? " smtp.mailfrom=" + spfDomain : "") };
        var signed = dkimDomains.Where(x => Printable(x)).Take(5).ToArray();
        if (signed.Length == 0) results.Add("dkim=" + dkim);
        else results.AddRange(signed.Select(x => "dkim=pass header.d=" + x));
        results.Add("dmarc=" + dmarc + (Printable(fromDomain) ? " header.from=" + fromDomain : ""));
        return "Authentication-Results: " + host + ";\r\n\t" + string.Join(";\r\n\t", results) + "\r\n";
    }

    private static bool Is(HeaderField field, string name) => field.Name.Equals(name, StringComparison.OrdinalIgnoreCase);

    // A value written into a header line cannot end it or open a comment.
    private static bool Printable(string? value) => value is { Length: > 0 and <= 320 } &&
        value.All(x => x is > ' ' and <= '~' && x is not ('<' or '>' or '(' or ')' or ';'));
}
