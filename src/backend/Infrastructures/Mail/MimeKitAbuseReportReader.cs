using MimeKit;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>Reads a complaint report (RFC 5965) as mailbox providers write it. Like delivery reports, only its
/// beginning is read: the machine-readable part and the header of the reported message come first.</summary>
public sealed class MimeKitAbuseReportReader : IAbuseReportReader
{
    private const int MaximumReadBytes = 128 * 1024, MaximumFieldsBytes = 64 * 1024, MaximumReturnPaths = 2;

    public async Task<AbuseReport?> ReadAsync(Stream message, CancellationToken ct)
    {
        var options = ParserOptions.Default.Clone();
        options.MaxMimeDepth = 20;
        var head = new byte[MaximumReadBytes];
        var length = await message.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, ct);
        try
        {
            using var beginning = new MemoryStream(head, 0, length, writable: false);
            using var parsed = await MimeMessage.LoadAsync(options, beginning, persistent: true, ct);
            if (parsed.Body is not Multipart report || !report.ContentType.IsMimeType("multipart", "report") ||
                !"feedback-report".Equals(report.ContentType.Parameters["report-type"], StringComparison.OrdinalIgnoreCase) ||
                report.OfType<MessageFeedbackReport>().FirstOrDefault() is not { Content.Stream.Length: <= MaximumFieldsBytes } feedback)
                return null;
            var fields = feedback.Fields;
            var type = fields["Feedback-Type"]?.Trim();
            // "not-spam" takes a complaint back and "auth-failure" is about signatures: neither suppresses anybody.
            if (!"abuse".Equals(type, StringComparison.OrdinalIgnoreCase) &&
                !"fraud".Equals(type, StringComparison.OrdinalIgnoreCase)) return null;

            var original = await OriginalAsync(options, report, ct);
            var recipients = Values(fields, "Original-Rcpt-To").Select(Address).OfType<string>().Distinct()
                .Take(AbuseReport.MaximumRecipients).ToArray();
            var paths = Values(fields, "Original-Mail-From").Take(1)
                .Concat(original is null ? [] : Values(original, "Return-Path").Take(1))
                .Select(Address).OfType<string>().Distinct().Take(MaximumReturnPaths).ToArray();
            return new(recipients, paths, original is null ? null : MessageId(original),
                original is null ? null : FromDomain(options, original));
        }
        catch (FormatException) { return null; }
    }

    private static async Task<HeaderList?> OriginalAsync(ParserOptions options, Multipart report, CancellationToken ct)
    {
        foreach (var part in report)
        {
            // message/rfc822 and text/rfc822-headers.
            if (part is MessagePart attached) return attached.Message?.Headers;
            if (part is MimePart { Content: { } content } other && other.ContentType.IsMimeType("message", "rfc822-headers"))
            {
                using var decoded = content.Open();
                return await HeaderList.LoadAsync(options, decoded, ct);
            }
        }
        return null;
    }

    private static IEnumerable<string> Values(HeaderList headers, string name) => headers
        .Where(x => x.Field.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(x => x.Value);

    private static string? Address(string value)
    {
        var text = value.Trim();
        if (text.StartsWith("rfc822;", StringComparison.OrdinalIgnoreCase)) text = text[7..].Trim();
        if (text.StartsWith('<') && text.EndsWith('>')) text = text[1..^1];
        return SenderAddress.Normalize(text)?.ToLowerInvariant();
    }

    private static string? MessageId(HeaderList headers)
    {
        var values = Values(headers, "Message-ID").Take(2).ToArray();
        if (values.Length != 1 || values[0].Trim() is not ['<', .., '>'] value) return null;
        var id = value[1..^1].ToLowerInvariant();
        return AbuseReport.TryReadMessageId(id, out _, out _) ? id : null;
    }

    private static string? FromDomain(ParserOptions options, HeaderList headers)
    {
        var from = headers.Where(x => x.Id == HeaderId.From).Take(2).ToArray();
        if (from.Length != 1 || !InternetAddressList.TryParse(options, from[0].RawValue, out var addresses) ||
            addresses.Count != 1 || addresses[0] is not MailboxAddress mailbox) return null;
        var at = mailbox.Address.LastIndexOf('@');
        return at > 0 ? HostName.Normalize(mailbox.Address[(at + 1)..]) : null;
    }
}
