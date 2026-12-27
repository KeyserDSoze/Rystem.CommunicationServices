using System.Security.Cryptography;
using System.Text;
using Rystem.CommunicationServices.MailHost.Tests;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Complaint reports (RFC 5965) shaped like the ones mailbox providers send, and their DKIM signature.</summary>
internal static class SyntheticArf
{
    public const string Yahoo = "arf.mail.yahoo.com", YahooFrom = "feedback@arf.mail.yahoo.com";

    public static string MessageId(Guid message, string domain = "mail.test") => $"<{message:N}@{domain}>";

    /// <summary>The header of a message of the platform as a receiving provider has it.</summary>
    public static string Original(Guid message, string? returnPath = null, string from = "Sender <sender@mail.test>",
        string to = "first@example.org", string? messageId = null) =>
        (returnPath is null ? "" : $"Return-Path: <{returnPath}>\n") + $"""
        Received: from out.platform.test by mx.example.org with ESMTPS; Fri, 25 Dec 2026 10:00:00 +0000
        From: {from}
        To: {to}
        Subject: Subject
        Date: Fri, 25 Dec 2026 10:00:00 +0000
        Message-ID: {messageId ?? MessageId(message)}
        MIME-Version: 1.0
        """;

    /// <param name="fields">Further fields of the machine-readable part.</param>
    public static byte[] Report(string to, string original, string fields = "", string from = YahooFrom,
        string type = "abuse", string originalType = "message/rfc822") => SyntheticDsn.Bytes($"""
        From: Mail AntiSpam Feedback <{from}>
        To: {to}
        Subject: complaint about your message
        Date: Fri, 25 Dec 2026 12:00:00 +0000
        MIME-Version: 1.0
        Content-Type: multipart/report; report-type=feedback-report; boundary="arf-1"

        --arf-1
        Content-Type: text/plain; charset=us-ascii

        This is an abuse report for a message you sent.

        --arf-1
        Content-Type: message/feedback-report

        Feedback-Type: {type}
        User-Agent: SyntheticFeedback/1.0
        Version: 1
        {fields}

        --arf-1
        Content-Type: {originalType}
        Content-Disposition: inline

        {original}

        --arf-1--

        """.Replace("\n\n\n", "\n\n", StringComparison.Ordinal));

    /// <summary>As Yahoo writes it: who complained and what the envelope sender was.</summary>
    public static byte[] Named(string to, string original, string recipient = "first@example.org",
        string? mailFrom = null) => Report(to, original,
        (mailFrom is null ? "" : $"Original-Mail-From: <{mailFrom}>\n") + $"Original-Rcpt-To: <{recipient}>");

    /// <summary>As Microsoft writes it since 2026: headers only, every address hidden, no field about the recipient.
    /// </summary>
    public static byte[] Redacted(string to, Guid message, string from = "staff@hotmail.com") => Report(to, $"""
        From: <X>
        To: Undisclosed Recipients <X>
        Subject: Subject
        Message-ID: {MessageId(message)}
        """, from: from, originalType: "message/rfc822-headers");
}

/// <summary>A DKIM key of a feedback provider, its record in a synthetic zone, and signatures whose every tag the
/// test chooses (RFC 6376, relaxed/relaxed).</summary>
internal sealed class FeedbackSigner(string domain = SyntheticArf.Yahoo, string selector = "fbl") : IDisposable
{
    private readonly RSA key = RSA.Create(2048);
    public string Domain => domain;
    public void Dispose() => key.Dispose();

    public FakeDns Publish(FakeDns dns) => dns.Txt(selector + "._domainkey." + domain,
        "v=DKIM1; k=rsa; p=" + Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));

    /// <param name="fields">The header names of h=, in order.</param>
    /// <param name="tags">Further tags, such as "x=1; l=10;".</param>
    public byte[] Sign(byte[] message, string fields = "from:to:subject:date:mime-version:content-type",
        string tags = "")
    {
        var text = Encoding.ASCII.GetString(message);
        var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var headers = Unfold(text[..(end + 2)]);
        var body = text[(end + 4)..];
        var lines = body.Split("\r\n").Select(x => Collapse(x).TrimEnd(' ')).ToList();
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        var canonicalBody = string.Concat(lines.Select(x => x + "\r\n"));
        var bodyHash = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(canonicalBody)));
        var value = $"v=1; a=rsa-sha256; c=relaxed/relaxed; d={domain}; s={selector}; {tags}h={fields}; bh={bodyHash}; b=";
        var signed = new StringBuilder();
        var used = new HashSet<int>();
        foreach (var name in fields.Split(':'))
            // Each naming takes the next instance from the bottom (RFC 6376 5.4.2).
            for (var i = headers.Count - 1; i >= 0; i--)
                if (!used.Contains(i) && headers[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    used.Add(i);
                    signed.Append(Canonical(headers[i].Name, headers[i].Value)).Append("\r\n");
                    break;
                }
        signed.Append(Canonical("DKIM-Signature", value));
        var signature = Convert.ToBase64String(key.SignData(Encoding.ASCII.GetBytes(signed.ToString()),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        return Encoding.ASCII.GetBytes($"DKIM-Signature: {value}{signature}\r\n{text}");
    }

    private static string Collapse(string value) =>
        System.Text.RegularExpressions.Regex.Replace(value, "[ \t]+", " ");

    private static string Canonical(string name, string value) =>
        name.ToLowerInvariant() + ":" + Collapse(value).Trim(' ');

    private static List<(string Name, string Value)> Unfold(string header)
    {
        var fields = new List<(string, string)>();
        foreach (var line in header.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            if (line[0] is ' ' or '\t') fields[^1] = (fields[^1].Item1, fields[^1].Item2 + line);
            else fields.Add((line[..line.IndexOf(':')], line[(line.IndexOf(':') + 1)..]));
        }
        return fields;
    }
}
