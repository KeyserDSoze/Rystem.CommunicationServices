using System.Globalization;
using System.Text;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Domains.Mail.Submission;

public enum SubmissionRefusal { None, Malformed, NotAscii, HeaderTooLarge, Author }

/// <param name="Message">What is sent, when nothing was refused.</param>
public sealed record SubmissionHeaderResult(SubmissionRefusal Refusal, byte[]? Message = null)
{
    public override string ToString() => $"SubmissionHeaderResult {Refusal}";
}

/// <summary>What a submitted message may say in its header (008-FR-026, FR-027). The header is read strictly, because
/// a form that two programs read differently could show a recipient an author nobody authorized. The body is copied
/// as it is.</summary>
public static class SubmissionHeaders
{
    public const int MaximumFields = 100, MaximumHeaderBytes = 64 * 1024;
    private const int MaximumLineBytes = 998;

    // The server's to write, or never to leave it. Content-Length would be dropped on the way and Bcc is only an envelope.
    private static readonly HashSet<string> Removed = new(StringComparer.OrdinalIgnoreCase)
        { "Bcc", "Return-Path", "Received", "Authentication-Results", "DKIM-Signature", "Content-Length" };

    // Whole families of fields: what a later hop writes, and what relays of the common providers obey as orders
    // (further recipients past suppression and limits, or other settings of the platform's own account).
    private static readonly string[] RemovedPrefixes =
    [
        "ARC-", "Resend-", "Resent-",
        "X-SMTPAPI", "X-SG-", // SendGrid
        "X-MC-", "X-Mandrill-", // Mailchimp Transactional
        "X-SES-", "X-Mailgun-", "X-PM-", "X-MSYS-", // Amazon, Mailgun, Postmark, SparkPost
        "X-Sib-", "X-Mailin-", "X-Brevo-", // Brevo
        "X-MJ-", "X-Mailjet-", "X-SMTP2GO-", "X-ElasticEmail-", "X-Postal-", "X-MT-", "X-MailerSend-",
        "X-SocketLabs-", "X-xs", "X-SMTPCOM-", "X-APIHEADER",
        "X-Virtual-MTA", "X-PMTA-", "X-Kumo-"
    ];

    private static readonly HashSet<string> Single = new(StringComparer.OrdinalIgnoreCase)
    {
        "From", "Sender", "To", "Cc", "Reply-To", "Subject", "Date", "Message-ID", "MIME-Version", "Content-Type",
        "Content-Transfer-Encoding", "Content-Disposition"
    };

    /// <param name="sender">The envelope sender, already normalized and authorized.</param>
    public static SubmissionHeaderResult Prepare(ReadOnlySpan<byte> message, string sender, DateTimeOffset now)
    {
        var end = message.StartsWith("\r\n"u8) ? 0 : message.IndexOf("\r\n\r\n"u8) is var at and >= 0 ? at + 2 : message.Length;
        var header = message[..end];
        var body = message[Math.Min(end + 2, message.Length)..];
        if (header.Length > MaximumHeaderBytes) return new(SubmissionRefusal.HeaderTooLarge);

        var fields = new List<(string Name, int Start, int Length)>();
        for (var offset = 0; offset < header.Length;)
        {
            var length = header[offset..].IndexOf("\r\n"u8);
            if (length < 0) return new(SubmissionRefusal.Malformed);
            var line = header.Slice(offset, length);
            if (length > MaximumLineBytes) return new(SubmissionRefusal.Malformed);
            foreach (var value in line)
            {
                if (value >= 128) return new(SubmissionRefusal.NotAscii);
                if (value is < 32 and not 9 or 127) return new(SubmissionRefusal.Malformed);
            }
            if (line[0] is (byte)' ' or (byte)'\t')
            {
                if (fields.Count == 0) return new(SubmissionRefusal.Malformed);
                fields[^1] = fields[^1] with { Length = fields[^1].Length + length + 2 };
            }
            else
            {
                var colon = line.IndexOf((byte)':');
                if (colon < 1 || line[..colon].IndexOfAny((byte)' ', (byte)'\t') >= 0) return new(SubmissionRefusal.Malformed);
                fields.Add((Encoding.ASCII.GetString(line[..colon]), offset, length + 2));
            }
            offset += length + 2;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var from = false;
        var claimed = false;
        using var output = new MemoryStream(message.Length + 256);
        var written = 0;
        foreach (var field in fields)
        {
            if (Removed.Contains(field.Name) || RemovedPrefixes.Any(x => field.Name.StartsWith(x, StringComparison.OrdinalIgnoreCase)))
                continue;
            var author = field.Name.Equals("From", StringComparison.OrdinalIgnoreCase);
            var agent = field.Name.Equals("Sender", StringComparison.OrdinalIgnoreCase);
            if (Single.Contains(field.Name) && !seen.Add(field.Name))
                return new(author || agent ? SubmissionRefusal.Author : SubmissionRefusal.Malformed);
            var bytes = header.Slice(field.Start, field.Length);
            // Complaints are correlated by the identifiers the platform writes (002-FR-052): no client brings one.
            if (field.Name.Equals("Message-ID", StringComparison.OrdinalIgnoreCase) &&
                AbuseReport.MayClaimMessageId(Encoding.ASCII.GetString(bytes[(field.Name.Length + 1)..])))
            {
                claimed = true;
                continue;
            }
            if (author || agent)
            {
                var value = Encoding.ASCII.GetString(bytes[(field.Name.Length + 1)..]).Replace("\r\n", "", StringComparison.Ordinal);
                if (!string.Equals(Mailbox(value), sender, StringComparison.OrdinalIgnoreCase))
                    return new(SubmissionRefusal.Author);
                from |= author;
                // The same as the author, so it says nothing.
                if (agent) continue;
            }
            output.Write(bytes);
            written++;
        }
        if (!from) return new(SubmissionRefusal.Author);

        void Add(string name, string value)
        {
            if (seen.Contains(name)) return;
            output.Write(Encoding.ASCII.GetBytes($"{name}: {value}\r\n"));
            written++;
        }
        // Written anew below.
        if (claimed) seen.Remove("Message-ID");
        Add("Date", now.UtcDateTime.ToString("ddd, dd MMM yyyy HH:mm:ss '+0000'", CultureInfo.InvariantCulture));
        Add("Message-ID", $"<{Guid.NewGuid():N}@{sender[(sender.LastIndexOf('@') + 1)..].ToLowerInvariant()}>");
        // Without it the MIME library adds one while signing, and what leaves would not be what was stored.
        Add("MIME-Version", "1.0");
        if (written > MaximumFields) return new(SubmissionRefusal.HeaderTooLarge);

        output.Write("\r\n"u8);
        // A message always has a body, if only an empty line, so that it serializes to these exact bytes.
        output.Write(body.IsEmpty ? "\r\n"u8 : body);
        return new(SubmissionRefusal.None, output.ToArray());
    }

    /// <summary>The address of a field that names exactly one mailbox, as "address" or "name &lt;address&gt;". Groups,
    /// lists, comments, routes and anything else are not read at all.</summary>
    private static string? Mailbox(string field)
    {
        var value = field.Trim(' ', '\t');
        if (!value.EndsWith('>')) return SenderAddress.Normalize(value);
        var quoted = false;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (quoted)
            {
                if (c == '\\') i++;
                else if (c == '"') quoted = false;
            }
            else if (c == '"') quoted = true;
            else if (c == '<') return SenderAddress.Normalize(value[(i + 1)..^1]);
            else if (c is '(' or ')' or '>' or '[' or ']' or ':' or ';' or '@' or '\\' or ',') return null;
        }
        return null;
    }
}
