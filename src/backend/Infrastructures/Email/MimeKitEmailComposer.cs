using System.Text;
using MimeKit;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class MimeKitEmailComposer(DomainAdmissionPolicy policy) : IEmailMimeComposer
{
    public OutboundEmail? Compose(OutboxLease lease,DateTimeOffset serverDate)
    {
        var envelope=OutboundEnvelope.TryCreate(lease,policy);
        if(envelope is null || serverDate==default) return null;
        var submission=lease.Submission;
        using var message=new MimeMessage();
        message.From.Add(new MailboxAddress(string.Empty,envelope.From));
        // Bcc recipients exist only in the transport envelope, never in a header.
        foreach(var recipient in envelope.To)
            message.To.Add(new MailboxAddress(string.Empty,recipient));
        foreach(var recipient in envelope.Cc)
            message.Cc.Add(new MailboxAddress(string.Empty,recipient));
        foreach(var address in envelope.ReplyTo)
            message.ReplyTo.Add(new MailboxAddress(string.Empty,address));
        message.Subject=submission.Subject;
        message.Date=serverDate.ToUniversalTime();
        message.MessageId=envelope.InternetMessageId;
        if (submission.HtmlBody is null)
            message.Body=CreateTextPart("plain",submission.TextBody!);
        else if (submission.TextBody is null)
            message.Body=CreateTextPart("html",submission.HtmlBody);
        else
        {
            var alternatives=new MultipartAlternative
            {
                CreateTextPart("plain",submission.TextBody),
                CreateTextPart("html",submission.HtmlBody)
            };
            message.Body=alternatives;
        }
        message.Prepare(EncodingConstraint.SevenBit);
        var options=FormatOptions.Default.Clone();
        options.NewLineFormat=NewLineFormat.Dos;
        options.EnsureNewLine=true;
        using var output=new MemoryStream();
        message.WriteTo(options,output);
        return new OutboundEmail(envelope,output.ToArray());
    }

    private static TextPart CreateTextPart(string mediaSubtype,string content)
    {
        var part=new TextPart(mediaSubtype);
        part.SetText(Encoding.UTF8,content.Replace("\n","\r\n",StringComparison.Ordinal));
        part.ContentTransferEncoding=ContentEncoding.Base64;
        return part;
    }
}
