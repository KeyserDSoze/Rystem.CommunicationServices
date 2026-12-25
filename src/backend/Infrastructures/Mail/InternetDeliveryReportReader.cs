using System.Text;
using MimeKit;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>Finds the delivery status of a report as Internet mail servers write it (folded fields, extension fields,
/// returned message of any encoding) and hands each recipient's group to the strict parser of the private channel,
/// which decides what the fields mean. Only the beginning of a report is read: a general MIME parser given megabytes
/// of crafted headers or parts costs gigabytes and minutes, and the status comes before the returned message.</summary>
public sealed class InternetDeliveryReportReader : IDeliveryReportReader
{
    private const int MaximumReadBytes = 128 * 1024, MaximumStatusBytes = 64 * 1024, MaximumRecipients = 20;
    private readonly DeliveryStatusReportParser parser = new();

    public async Task<IReadOnlyList<DsnRecipient>?> ReadAsync(Stream message, CancellationToken ct)
    {
        var options = ParserOptions.Default.Clone();
        options.MaxMimeDepth = 20;
        var head = new byte[MaximumReadBytes];
        var length = await message.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, ct);
        var cut = length == head.Length && await message.ReadAsync(new byte[1], ct) > 0;
        try
        {
            using var beginning = new MemoryStream(head, 0, length, writable: false);
            using var parsed = await MimeMessage.LoadAsync(options, beginning, persistent: true, ct);
            if (parsed.Body is not Multipart report || report.ContentType is null || !report.ContentType.IsMimeType("multipart", "report") ||
                !"delivery-status".Equals(report.ContentType.Parameters["report-type"], StringComparison.OrdinalIgnoreCase) ||
                report.OfType<MessageDeliveryStatus>().FirstOrDefault() is not { Content: { } content } status ||
                content.Stream is not { Length: <= MaximumStatusBytes } || cut && ReferenceEquals(report[^1], status))
                return null;
            var groups = status.StatusGroups;
            // The first group is about the report as a whole.
            if (groups.Count is < 2 or > MaximumRecipients + 1) return null;
            var recipients = new List<DsnRecipient>();
            for (var i = 1; i < groups.Count; i++)
                if (Read(groups[i]) is { } recipient) recipients.Add(recipient);
            return recipients;
        }
        catch (FormatException) { return null; }
    }

    private DsnRecipient? Read(HeaderList group)
    {
        var final = group["Final-Recipient"];
        var action = group["Action"];
        var status = group["Status"]?.Trim().Split(' ', 2)[0];
        if (final is null || action is null || status is null) return null;
        var canonical = "Reporting-MTA: dns; reporter.invalid\r\n\r\nFinal-Recipient: " +
            final.Replace("<", "", StringComparison.Ordinal).Replace(">", "", StringComparison.Ordinal).Trim() +
            "\r\nAction: " + action.Trim() + "\r\nStatus: " + status + "\r\n";
        // A value that is not one printable line would add fields.
        if (new[] { final, action, status }.Any(x => x.Any(c => c is < ' ' or > '~'))) return null;
        return parser.Parse(Encoding.ASCII.GetBytes(canonical))?.Recipients.SingleOrDefault();
    }
}
