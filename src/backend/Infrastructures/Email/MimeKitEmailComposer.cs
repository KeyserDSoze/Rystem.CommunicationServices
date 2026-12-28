using System.Globalization;
using System.Text;
using MimeKit;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class MimeKitEmailComposer(DomainAdmissionPolicy policy, OutboundSpool? spool = null) : IEmailMimeComposer
{
    public OutboundEmail? Compose(OutboxLease lease,DateTimeOffset serverDate)
    {
        var envelope=OutboundEnvelope.TryCreate(lease,policy);
        // A submitted message is never rebuilt from parts, and attachments are only composed with their content.
        if(envelope is null || envelope.Stored || envelope.Attachments.Count>0 || serverDate==default) return null;
        var submission=lease.Submission;
        return new OutboundEmail(envelope,Write(envelope.From,envelope.FromDisplayName,envelope.To,envelope.Cc,
            envelope.ReplyTo,submission,envelope.ListUnsubscribe,envelope.OneClick,serverDate,envelope.InternetMessageId));
    }

    public async Task<IDisposable?> RoomAsync(IReadOnlyList<AttachmentDescriptor> attachments,CancellationToken ct) =>
        spool is null ? null : await spool.ReserveAsync(RoomFor(attachments),ct);

    // The unsigned and the signed copy are both there while the message is signed. Base64, with its line breaks, stays
    // within seven fifths of the files, and the rest of the message within the size of a message without them.
    internal static long RoomFor(IReadOnlyList<AttachmentDescriptor> attachments) => 2*Math.Min(
        OutboundEmail.MaximumAttachmentMimeBytes,OutboundEmail.MaximumMimeBytes+attachments.Sum(x=>x.Length)*7/5);

    /// <summary>The same message with its files after the body, written into the spool and never held whole.</summary>
    public async Task<OutboundEmail?> ComposeAsync(OutboxLease lease,DateTimeOffset serverDate,
        IReadOnlyList<AttachmentContent> attachments,CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(attachments);
        var envelope=OutboundEnvelope.TryCreate(lease,policy);
        if(envelope is null || envelope.Stored || serverDate==default ||
            !attachments.Select(x=>x.Descriptor).SequenceEqual(envelope.Attachments)) return null;
        if(attachments.Count==0) return Compose(lease,serverDate);
        if(spool is null) return null;
        using var message=Build(envelope.From,envelope.FromDisplayName,envelope.To,envelope.Cc,envelope.ReplyTo,
            lease.Submission,envelope.ListUnsubscribe,envelope.OneClick,serverDate,envelope.InternetMessageId);
        var mixed=new Multipart("mixed") { message.Body! };
        message.Body=mixed;
        // Disposed with the message.
        foreach(var attachment in attachments)
            mixed.Add(Attachment(attachment.Descriptor,new Rewindable(attachment.Open,attachment.Descriptor.Length)));
        message.Prepare(EncodingConstraint.SevenBit);
        var mime=await spool.WriteAsync((target,token)=>message.WriteToAsync(StoredMime.Format(),target,token),
            OutboundEmail.MaximumAttachmentMimeBytes,ct);
        return new OutboundEmail(envelope,mime);
    }

    /// <summary>The message as it is sent. The content filter judges one written the same way before acceptance.</summary>
    /// <param name="stubs">Files named in the message without their content.</param>
    internal static byte[] Write(string from,string? fromDisplayName,IEnumerable<string> to,IEnumerable<string> cc,
        IEnumerable<string> replyTo,EmailSubmission submission,string? listUnsubscribe,bool oneClick,
        DateTimeOffset serverDate,string messageId,IReadOnlyList<AttachmentDescriptor>? stubs=null)
    {
        using var message=Build(from,fromDisplayName,to,cc,replyTo,submission,listUnsubscribe,oneClick,serverDate,messageId);
        if(stubs is { Count: >0 })
        {
            var mixed=new Multipart("mixed") { message.Body! };
            message.Body=mixed;
            foreach(var stub in stubs) mixed.Add(Attachment(stub,new MemoryStream()));
        }
        message.Prepare(EncodingConstraint.SevenBit);
        using var output=new MemoryStream();
        message.WriteTo(StoredMime.Format(),output);
        return output.ToArray();
    }

    private static MimeMessage Build(string from,string? fromDisplayName,IEnumerable<string> to,IEnumerable<string> cc,
        IEnumerable<string> replyTo,EmailSubmission submission,string? listUnsubscribe,bool oneClick,
        DateTimeOffset serverDate,string messageId)
    {
        var message=new MimeMessage();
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
        return message;
    }

    private static MimePart Attachment(AttachmentDescriptor descriptor,Stream content)
    {
        var slash=descriptor.MediaType.IndexOf('/');
        var part=new MimePart(descriptor.MediaType[..slash],descriptor.MediaType[(slash+1)..])
        {
            ContentTransferEncoding=ContentEncoding.Base64,
            Content=new MimeContent(content)
        };
        part.Headers.Add(HeaderId.ContentDisposition,ContentDisposition.Attachment);
        part.Headers[part.Headers.IndexOf(HeaderId.ContentDisposition)].SetRawValue(Disposition(descriptor.FileName));
        return part;
    }

    // Written here: MimeKit's own parameter encoding can split a character and reads encoded words inside quotes.
    private static byte[] Disposition(string fileName)
    {
        var value=new StringBuilder(" attachment;\r\n\t");
        var quoted=fileName.Replace("\\","\\\\",StringComparison.Ordinal).Replace("\"","\\\"",StringComparison.Ordinal);
        if(quoted.Length<=64 && fileName.All(c=>c is >=' ' and <='~') && !fileName.Contains("=?",StringComparison.Ordinal))
            value.Append("filename=\"").Append(quoted).Append('"');
        else
        {
            // RFC 2231: percent-encoded UTF-8 in short continuations, never splitting a character.
            var segments=new List<StringBuilder> { new("utf-8''") };
            var buffer=new byte[4];
            foreach(var rune in fileName.EnumerateRunes())
            {
                var encoded=new StringBuilder();
                foreach(var octet in buffer.AsSpan(0,rune.EncodeToUtf8(buffer)))
                {
                    if(char.IsAsciiLetterOrDigit((char)octet) || AttributeSpecials.Contains((char)octet)) encoded.Append((char)octet);
                    else encoded.Append('%').Append(octet.ToString("X2",CultureInfo.InvariantCulture));
                }
                if(segments[^1].Length+encoded.Length>60) segments.Add(new());
                segments[^1].Append(encoded);
            }
            value.AppendJoin(";\r\n\t",segments.Select((segment,i)=>$"filename*{i}*={segment}"));
        }
        return Encoding.ASCII.GetBytes(value.Append("\r\n").ToString());
    }

    private const string AttributeSpecials="!#$&+-.^_`|~";

    // MimeKit reads content from the start as often as it writes the message; the store only reads forward.
    private sealed class Rewindable(Func<CancellationToken,Task<Stream>> open,long length) : Stream
    {
        private Stream? current;
        private long position;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => position; set => Seek(value,SeekOrigin.Begin); }

        public override long Seek(long offset,SeekOrigin origin)
        {
            var target=origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => position+offset, _ => length+offset };
            if(target==position) return position;
            if(target!=0) throw new NotSupportedException();
            current?.Dispose();
            current=null;
            return position=0;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken cancellationToken=default)
        {
            current??=await open(cancellationToken);
            var read=await current.ReadAsync(buffer,cancellationToken);
            position+=read;
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer,int offset,int count,CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset,count),cancellationToken).AsTask();
        public override int Read(byte[] buffer,int offset,int count) =>
            ReadAsync(buffer.AsMemory(offset,count)).AsTask().GetAwaiter().GetResult();
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer,int offset,int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if(disposing) current?.Dispose();
            base.Dispose(disposing);
        }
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

/// <summary>An accepted request as it would be sent now. Its Message-ID and date are not the ones it will get, and its
/// attachments are empty: the filter judges their names and types, and the malware scanner their content.</summary>
public sealed class MimeKitContentDraft : IContentDraft
{
    public byte[] Write(EmailSubmission submission) => MimeKitEmailComposer.Write(submission.From,submission.SenderName,
        submission.Recipients,submission.Cc,submission.ReplyTo,submission,
        UnsubscribeHeaders.Value(submission.UnsubscribeUrl,submission.Unsubscribe?.Mailto),
        submission.UnsubscribeUrl is not null,DateTimeOffset.UtcNow,
        Guid.NewGuid().ToString("N")+submission.From[submission.From.LastIndexOf('@')..],
        submission.Attachments.Select(x=>x.Descriptor!).ToArray());
}
