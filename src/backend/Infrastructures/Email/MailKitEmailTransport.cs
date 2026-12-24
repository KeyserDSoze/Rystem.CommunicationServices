using System.Security.Authentication;
using System.Security.Cryptography;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using Rystem.CommunicationServices.Business.Email;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>Internal relay adapter. Caller must already hold the durable dispatch fence and trusted signature.</summary>
public sealed class MailKitEmailTransport(SmtpRelayOptions options) : IEmailTransport
{
    public static readonly TimeSpan HandoffTimeout=TimeSpan.FromSeconds(45);

    public async Task<EmailTransportOutcome> SendAsync(OutboundEmail signedEmail,CancellationToken ct)
    {
        byte[]? bytes=null;
        try
        {
            ct.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(signedEmail);
            var feedback=signedEmail.FeedbackToken;
            var dsn=options.DsnReturnPath is not null;
            if(dsn && (feedback is null || feedback==Guid.Empty || feedback==signedEmail.Envelope.MessageId))
                return EmailTransportOutcome.Uncertain;
            bytes=signedEmail.CopyMime();
            if (!IsSevenBitWire(bytes)) return EmailTransportOutcome.Uncertain;
            using var input=new MemoryStream(bytes,writable:false);
            using var message=MimeMessage.Load(input);
            if (!MatchesEnvelope(message,signedEmail.Envelope)) return EmailTransportOutcome.Uncertain;
            var format=FormatOptions.Default.Clone();
            format.NewLineFormat=NewLineFormat.Dos;
            format.EnsureNewLine=true;
            // Do not hand a representation to SMTP that already changed during parsing.
            using (var roundtrip=new MemoryStream())
            {
                message.WriteTo(format,roundtrip);
                if (!roundtrip.ToArray().AsSpan().SequenceEqual(bytes)) return EmailTransportOutcome.Uncertain;
            }
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(HandoffTimeout);
            using var client=new CorrelatedSmtpClient(dsn?feedback:null)
            {
                Timeout=(int)HandoffTimeout.TotalMilliseconds,
                SslProtocols=SslProtocols.Tls12 | SslProtocols.Tls13,
                CheckCertificateRevocation=true,
                DeliveryStatusNotificationType=dsn?DeliveryStatusNotificationType.HeadersOnly:DeliveryStatusNotificationType.Unspecified
            };
            var tls=options.Tls==SmtpRelayTls.StartTls?SecureSocketOptions.StartTls:SecureSocketOptions.SslOnConnect;
            await client.ConnectAsync(options.Host,options.Port,tls,deadline.Token);
            if (!client.IsSecure) return EmailTransportOutcome.Uncertain;
            if (options.Username is not null)
                await client.AuthenticateAsync(options.Username,options.Password!,deadline.Token);
            // Check the final capability set after TLS and optional authentication.
            if(dsn && !client.Capabilities.HasFlag(SmtpCapabilities.Dsn)) return EmailTransportOutcome.Uncertain;
            // Default MailKit recipient rejection throws; do not override it to allow partial acceptance.
            await client.SendAsync(format,message,new MailboxAddress(string.Empty,options.DsnReturnPath??signedEmail.Envelope.From),
                signedEmail.Envelope.Recipients.Select(address=>new MailboxAddress(string.Empty,address)),deadline.Token);
            // Positive DATA acceptance is final for this adapter; QUIT failure cannot undo it.
            try { await client.DisconnectAsync(true,deadline.Token); }
            catch (Exception) { }
            return EmailTransportOutcome.Accepted;
        }
        catch (Exception)
        {
            // No exception details, protocol logger, addresses, credentials or raw SMTP replies.
            return EmailTransportOutcome.Uncertain;
        }
        finally { if(bytes is not null) CryptographicOperations.ZeroMemory(bytes); }
    }

    // MailKit's SMTP extension hooks are intentionally scoped to this one client/send.
    // The UUID is separate from Message-ID and never inserted into signed MIME headers.
    private sealed class CorrelatedSmtpClient(Guid? token) : SmtpClient
    {
        protected override string? GetEnvelopeId(MimeMessage message)=>token?.ToString("N");
        protected override DeliveryStatusNotification? GetDeliveryStatusNotifications(MimeMessage message,MailboxAddress mailbox)=>
            token.HasValue?DeliveryStatusNotification.Failure | DeliveryStatusNotification.Delay:null;
    }

    private static bool IsSevenBitWire(byte[] bytes)
    {
        if(bytes.Length<2 || bytes[^2]!=13 || bytes[^1]!=10) return false;
        var lineLength=0;
        for(var i=0;i<bytes.Length;i++)
        {
            var b=bytes[i];
            if(b==13)
            {
                if(i+1>=bytes.Length || bytes[i+1]!=10 || lineLength>998) return false;
                lineLength=0;
                i++;
            }
            else
            {
                if(b!=9 && b is <32 or >126) return false;
                lineLength++;
            }
        }
        return true;
    }

    private static bool MatchesEnvelope(MimeMessage message,OutboundEnvelope envelope)
    {
        // A signature header is required, not independently verified here.
        // The trusted current-key signer and authorization/lease gate are separate prerequisites.
        List<string> required=["From","To","Subject","Date","Message-Id","MIME-Version","DKIM-Signature"];
        if(envelope.Cc.Count>0) required.Add("Cc");
        if(envelope.ReplyTo.Count>0) required.Add("Reply-To");
        // The closed header list also excludes Bcc; Bcc recipients are only in the envelope.
        if(required.Any(name=>message.Headers.Count(h=>h.Field.Equals(name,StringComparison.OrdinalIgnoreCase))!=1) ||
            message.Headers.Any(h=>!required.Contains(h.Field,StringComparer.OrdinalIgnoreCase)) ||
            message.From.Count!=1 || message.From[0] is not MailboxAddress from ||
            !string.Equals(from.GetAddress(true),envelope.From,StringComparison.Ordinal) ||
            // Only the sender's configured name, or none when it has none.
            !string.Equals(from.Name??string.Empty,envelope.FromDisplayName??string.Empty,StringComparison.Ordinal) ||
            !string.Equals(message.MessageId,envelope.InternetMessageId,StringComparison.Ordinal) ||
            !IsAddressList(message.To,envelope.To) ||
            !IsAddressList(message.Cc,envelope.Cc) ||
            !IsAddressList(message.ReplyTo,envelope.ReplyTo))
            return false;
        return IsComposedBody(message.Body);
    }

    // Bare mailboxes only, so no display name or group can carry another address.
    // Parsing turns punycode domains back into Unicode; compare the encoded form.
    private static bool IsAddressList(InternetAddressList header,IReadOnlyList<string> expected) =>
        header.Count==expected.Count &&
        header.All(address=>address is MailboxAddress mailbox && string.IsNullOrEmpty(mailbox.Name)) &&
        header.Mailboxes.Select(x=>x.GetAddress(true)).SequenceEqual(expected,StringComparer.Ordinal);

    // Only the composer's shapes: one text part, or plain then HTML alternatives.
    private static bool IsComposedBody(MimeEntity? body)
    {
        if(body is TextPart single) return IsTextPart(single,"plain") || IsTextPart(single,"html");
        return body is Multipart parts && parts.ContentType.IsMimeType("multipart","alternative") &&
            parts.Count==2 && string.IsNullOrEmpty(parts.Preamble) && string.IsNullOrEmpty(parts.Epilogue) &&
            parts.Headers.Count==1 && parts.Headers[0].Id==HeaderId.ContentType &&
            parts[0] is TextPart plain && IsTextPart(plain,"plain") &&
            parts[1] is TextPart html && IsTextPart(html,"html");
    }

    private static bool IsTextPart(TextPart part,string subtype) =>
        part.ContentType.IsMimeType("text",subtype) &&
        part.ContentTransferEncoding==ContentEncoding.Base64 &&
        string.Equals(part.ContentType.Charset,"utf-8",StringComparison.OrdinalIgnoreCase) &&
        part.Headers.Count==2 &&
        part.Headers.Count(h=>h.Id==HeaderId.ContentType)==1 &&
        part.Headers.Count(h=>h.Id==HeaderId.ContentTransferEncoding)==1;
}
