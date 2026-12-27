using System.Text;
using MimeKit;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class MimeKitEmailComposer(DomainAdmissionPolicy policy) : IEmailMimeComposer
{
    public OutboundEmail? Compose(OutboxLease lease,DateTimeOffset serverDate)
    {
        var envelope=OutboundEnvelope.TryCreate(lease,policy);
        // A submitted message is never rebuilt from parts.
        if(envelope is null || envelope.Stored || serverDate==default) return null;
        var submission=lease.Submission;
        return new OutboundEmail(envelope,Write(envelope.From,envelope.FromDisplayName,envelope.To,envelope.Cc,
            envelope.ReplyTo,submission,envelope.ListUnsubscribe,envelope.OneClick,serverDate,envelope.InternetMessageId));
    }

    /// <summary>The message as it is sent. The content filter judges one written the same way before acceptance.</summary>
    internal static byte[] Write(string from,string? fromDisplayName,IEnumerable<string> to,IEnumerable<string> cc,
        IEnumerable<string> replyTo,EmailSubmission submission,string? listUnsubscribe,bool oneClick,
        DateTimeOffset serverDate,string messageId)
    {
        using var message=new MimeMessage();
        message.From.Add(new MailboxAddress(string.Empty,from));
        if(fromDisplayName is { } name)
            message.Headers[message.Headers.IndexOf(HeaderId.From)].SetRawValue(NamedMailbox(name,from));
        // Bcc recipients exist only in the transport envelope, never in a header.
        foreach(var recipient in to)
            message.To.Add(new MailboxAddress(string.Empty,recipient));
        foreach(var recipient in cc)
            message.Cc.Add(new MailboxAddress(string.Empty,recipient));
        foreach(var address in replyTo)
            message.ReplyTo.Add(new MailboxAddress(string.Empty,address));
        message.Subject=submission.Subject;
        if (listUnsubscribe is { } unsubscribe)
        {
            // Folded here, between the two URIs only: MimeKit must not break inside one.
            message.Headers.Add(HeaderId.ListUnsubscribe,unsubscribe);
            message.Headers[message.Headers.IndexOf(HeaderId.ListUnsubscribe)].SetRawValue(
                Encoding.ASCII.GetBytes("\r\n "+unsubscribe.Replace(">, <",">,\r\n <",StringComparison.Ordinal)+"\r\n"));
            if (oneClick) message.Headers.Add(HeaderId.ListUnsubscribePost,UnsubscribeHeaders.OneClick);
        }
        message.Date=serverDate.ToUniversalTime();
        message.MessageId=messageId;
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
        return output.ToArray();
    }

    private const string AtomSpecials="!#$%&'*+-/=?^_`{|}~";

    // MimeKit's folding of names can lose repeated spaces or mix quoted and encoded words,
    // so the header value is written here: atoms, one quoted string, or UTF-8 encoded words.
    private static byte[] NamedMailbox(string name,string address)
    {
        string phrase;
        if(name.All(c=>c is >=' ' and <='~'))
            phrase=name.Split(' ').All(word=>word.Length>0 && word.All(c=>char.IsAsciiLetterOrDigit(c) || AtomSpecials.Contains(c)))
                ?name:"\""+name.Replace("\\","\\\\",StringComparison.Ordinal).Replace("\"","\\\"",StringComparison.Ordinal)+"\"";
        else
            phrase=string.Join("\r\n ",EncodedWords(name));
        // Keep the short form on one line; otherwise the address folds onto its own line.
        var separator="From: ".Length+phrase.Length+address.Length+3<=76?" ":"\r\n ";
        return Encoding.ASCII.GetBytes(" "+phrase+separator+"<"+address+">\r\n");
    }

    private static IEnumerable<string> EncodedWords(string value)
    {
        // 45 bytes encode to a 72-character word, inside the RFC 2047 limit; characters are never split.
        var chunk=new List<byte>(45);
        var buffer=new byte[4];
        foreach(var rune in value.EnumerateRunes())
        {
            var length=rune.EncodeToUtf8(buffer);
            if(chunk.Count+length>45)
            {
                yield return "=?utf-8?b?"+Convert.ToBase64String(chunk.ToArray())+"?=";
                chunk.Clear();
            }
            chunk.AddRange(buffer.AsSpan(0,length));
        }
        yield return "=?utf-8?b?"+Convert.ToBase64String(chunk.ToArray())+"?=";
    }

    private static TextPart CreateTextPart(string mediaSubtype,string content)
    {
        var part=new TextPart(mediaSubtype);
        part.SetText(Encoding.UTF8,content.Replace("\n","\r\n",StringComparison.Ordinal));
        part.ContentTransferEncoding=ContentEncoding.Base64;
        return part;
    }
}

/// <summary>An accepted request as it would be sent now. Its Message-ID and date are not the ones it will get.</summary>
public sealed class MimeKitContentDraft : IContentDraft
{
    public byte[] Write(EmailSubmission submission) => MimeKitEmailComposer.Write(submission.From,submission.SenderName,
        submission.Recipients,submission.Cc,submission.ReplyTo,submission,
        UnsubscribeHeaders.Value(submission.UnsubscribeUrl,submission.Unsubscribe?.Mailto),
        submission.UnsubscribeUrl is not null,DateTimeOffset.UtcNow,
        Guid.NewGuid().ToString("N")+submission.From[submission.From.LastIndexOf('@')..]);
}
