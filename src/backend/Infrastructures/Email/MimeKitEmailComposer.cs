using System.Text;
using MimeKit;
using Rystem.CommunicationServices.Business.Email;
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
        using var message=new MimeMessage();
        message.From.Add(new MailboxAddress(string.Empty,envelope.From));
        if(envelope.FromDisplayName is { } name)
            message.Headers[message.Headers.IndexOf(HeaderId.From)].SetRawValue(NamedMailbox(name,envelope.From));
        // Bcc recipients exist only in the transport envelope, never in a header.
        foreach(var recipient in envelope.To)
            message.To.Add(new MailboxAddress(string.Empty,recipient));
        foreach(var recipient in envelope.Cc)
            message.Cc.Add(new MailboxAddress(string.Empty,recipient));
        foreach(var address in envelope.ReplyTo)
            message.ReplyTo.Add(new MailboxAddress(string.Empty,address));
        message.Subject=submission.Subject;
        if (envelope.ListUnsubscribe is { } unsubscribe)
        {
            // Folded here, between the two URIs only: MimeKit must not break inside one.
            message.Headers.Add(HeaderId.ListUnsubscribe,unsubscribe);
            message.Headers[message.Headers.IndexOf(HeaderId.ListUnsubscribe)].SetRawValue(
                Encoding.ASCII.GetBytes("\r\n "+unsubscribe.Replace(">, <",">,\r\n <",StringComparison.Ordinal)+"\r\n"));
            if (envelope.OneClick) message.Headers.Add(HeaderId.ListUnsubscribePost,UnsubscribeHeaders.OneClick);
        }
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
