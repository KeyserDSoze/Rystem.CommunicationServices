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
        foreach(var recipient in envelope.Recipients)
            message.To.Add(new MailboxAddress(string.Empty,recipient));
        message.Subject=submission.Subject;
        message.Date=serverDate.ToUniversalTime();
        message.MessageId=envelope.InternetMessageId;
        var body=new TextPart("plain");
        body.SetText(Encoding.UTF8,submission.TextBody.Replace("\n","\r\n",StringComparison.Ordinal));
        body.ContentTransferEncoding=ContentEncoding.Base64;
        message.Body=body;
        message.Prepare(EncodingConstraint.SevenBit);
        var options=FormatOptions.Default.Clone();
        options.NewLineFormat=NewLineFormat.Dos;
        options.EnsureNewLine=true;
        using var output=new MemoryStream();
        message.WriteTo(options,output);
        return new OutboundEmail(envelope,output.ToArray());
    }
}
