using MimeKit;
using MimeKit.Utils;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>The server-generated message of an access notice, from the postmaster of the user's own domain.</summary>
public static class AccessNoticeMessage
{
    public const int MaximumBytes = 64 * 1024;

    public static MemoryStream Create(AccessNotice notice, string address)
    {
        var domain = address[(address.LastIndexOf('@') + 1)..];
        using var message = new MimeMessage();
        message.From.Add(new MailboxAddress("Mail administration", "postmaster@" + domain));
        message.To.Add(new MailboxAddress(string.Empty, address));
        message.Subject = notice.Subject;
        message.Date = DateTimeOffset.UtcNow;
        message.MessageId = MimeUtils.GenerateMessageId(domain);
        message.Headers.Add(HeaderId.AutoSubmitted, "auto-generated");
        message.Body = new TextPart("plain") { Text = notice.Text };
        var stream = new MemoryStream();
        var format = FormatOptions.Default.Clone();
        format.NewLineFormat = NewLineFormat.Dos;
        message.Prepare(EncodingConstraint.SevenBit);
        message.WriteTo(format, stream);
        stream.Position = 0;
        return stream;
    }
}
