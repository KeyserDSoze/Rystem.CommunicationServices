using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Mail;
using AuthenticationException = MailKit.Security.AuthenticationException;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>
/// One SMTP session to one relay. Everything up to the fence can be tried again; after it, only a failure once the
/// message data started and without a parsed final reply is uncertain (002-FR-012, 002-FR-013).
/// </summary>
public sealed class MailKitEmailTransport(SmtpRelayOptions? options, SafeSocketConnector? connector = null,
    SmtpAdditionalTrust? trust = null, TimeSpan? handoffTimeout = null) : IDeliveryTransport
{
    public static readonly TimeSpan HandoffTimeout=TimeSpan.FromSeconds(45);

    public async Task<DeliveryResult> DeliverAsync(DeliveryRequest request,
        Func<CancellationToken,Task<HandoffGrant?>> beginHandoff,CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(beginHandoff);
        // A unit reserved for direct delivery is never handed to a relay.
        if(request.Direct is not null) return Unsent(request,RecipientState.Deferred,"not_configured");
        var format=StoredMime.Format();
        // Local work only: a cancelled attempt is answered below, after it.
        using var wire=await LoadAsync(request,format,CancellationToken.None);
        if(wire is null) return Unsent(request,RecipientState.Failed,"invalid_message");
        var message=wire.Message;
        // A saved relay is never replaced by the deployment relay.
        var deployment=request.Relay is null?options:null;
        if(request.Relay is null && deployment is null) return Unsent(request,RecipientState.Deferred,"not_configured");
        var dsn=deployment?.DsnReturnPath is not null;

        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(handoffTimeout??HandoffTimeout);
        using var boundary=new DataBoundary();
        using var client=new SessionClient(boundary)
        {
            Timeout=(int)(handoffTimeout??HandoffTimeout).TotalMilliseconds,
            SslProtocols=SslProtocols.Tls12 | SslProtocols.Tls13,
            CheckCertificateRevocation=true,
            DeliveryStatusNotificationType=dsn?DeliveryStatusNotificationType.HeadersOnly:DeliveryStatusNotificationType.Unspecified
        };
        SmtpAdditionalTrust.Apply(client,trust);
        Socket? socket=null;
        try
        {
            var authenticating=false;
            try
            {
                ct.ThrowIfCancellationRequested();
                if(request.Relay is { } relay)
                {
                    if(connector is null) return Unsent(request,RecipientState.Deferred,"not_configured");
                    // Every resolved address is checked, and the connection goes to the checked one.
                    socket=await connector.ConnectAsync(relay.Host,relay.Port,relay.AllowPrivate,deadline.Token);
                    await client.ConnectAsync(socket,relay.Host,relay.Port,
                        relay.Tls==RelayTlsMode.StartTls?SecureSocketOptions.StartTls:SecureSocketOptions.SslOnConnect,
                        deadline.Token);
                }
                else
                {
                    await client.ConnectAsync(deployment!.Host,deployment.Port,
                        deployment.Tls==SmtpRelayTls.StartTls?SecureSocketOptions.StartTls:SecureSocketOptions.SslOnConnect,
                        deadline.Token);
                }
                if(!client.IsSecure) return Unsent(request,RecipientState.Deferred,"tls_failed");
                authenticating=true;
                if(request.Relay is { } saved) await client.AuthenticateAsync(saved.Username,saved.Password,deadline.Token);
                else if(deployment!.Username is not null)
                    await client.AuthenticateAsync(deployment.Username,deployment.Password!,deadline.Token);
                // Check the final capability set after TLS and optional authentication.
                if(dsn && !client.Capabilities.HasFlag(SmtpCapabilities.Dsn))
                    return Unsent(request,RecipientState.Deferred,"dsn_unsupported");
                if(!CanCarry(client,message))
                    return Unsent(request,RecipientState.Failed,"encoding_unsupported");
                if(client.MaxSize>0 && wire.Length>client.MaxSize)
                    return Unsent(request,RecipientState.Rejected,"message_too_large",552,"5.3.4");
            }
            // Nothing has been offered yet, so even a permanent reply here is worth another attempt.
            catch(Exception ex)
            {
                var reply=ex as SmtpCommandException;
                return Unsent(request,RecipientState.Deferred,SetupReason(ex,authenticating),
                    reply is null?null:(int)reply.StatusCode,SmtpReplyClassifier.EnhancedStatus(reply?.Message));
            }

            // The durable fence; its failure belongs to the caller.
            var grant=await beginHandoff(ct);
            // Connecting and signing in had their time; a large message now gets what its size takes.
            if(grant is not null && OutboundEmail.ExtraSendTime(wire.Length) is var extra && extra>TimeSpan.Zero)
            {
                var sending=(handoffTimeout??HandoffTimeout)+extra;
                client.Timeout=(int)sending.TotalMilliseconds;
                deadline.CancelAfter(sending);
            }
            var result=grant is null?new DeliveryResult(false,[],"not_started")
                :await TransmitAsync(client,boundary,format,message,request,deployment,grant,deadline.Token);
            // A final reply is already recorded; a failing QUIT cannot undo it.
            try { if(client.IsConnected) await client.DisconnectAsync(true,deadline.Token); }
            catch(Exception) { }
            return result;
        }
        finally { socket?.Dispose(); }
    }

    private static async Task<DeliveryResult> TransmitAsync(SessionClient client,DataBoundary boundary,FormatOptions format,
        MimeMessage message,DeliveryRequest request,SmtpRelayOptions? deployment,HandoffGrant grant,CancellationToken ct)
    {
        var addresses=grant.Recipients;
        var mailboxes=addresses.Select(address=>new MailboxAddress(string.Empty,address)).ToArray();
        DeliveryResult Result(RecipientState state,int? code,string? enhanced,string? reason) => new(true,
            mailboxes.Select((mailbox,i)=>client.Refused.TryGetValue(mailbox,out var refused)
                ?new RecipientOutcome(addresses[i],refused.State,refused.Code,refused.Enhanced)
                :new RecipientOutcome(addresses[i],state,code,enhanced)).ToArray(),reason);

        if(deployment?.DsnReturnPath is not null)
        {
            // The envelope identifier is private and never the message identifier.
            if(grant.FeedbackToken==Guid.Empty || grant.FeedbackToken==request.Email.Envelope.MessageId)
                return Result(RecipientState.Deferred,null,null,"invalid_correlation");
            client.EnvelopeId=grant.FeedbackToken;
        }
        var sender=deployment?.DsnReturnPath??request.Email.Envelope.From;
        // Aligned mode (002-FR-031): the token in the envelope brings reports back to the platform.
        if(request.ReturnPathLabel is { } label)
        {
            if(grant.FeedbackToken==Guid.Empty) return Result(RecipientState.Deferred,null,null,"invalid_correlation");
            var from=request.Email.Envelope.From;
            sender=ReturnPathAddress.Format(grant.FeedbackToken,label,from[(from.LastIndexOf('@')+1)..]);
        }
        try
        {
            var response=await client.SendAsync(format,message,new MailboxAddress(string.Empty,sender),mailboxes,ct);
            return Result(RecipientState.Accepted,250,SmtpReplyClassifier.EnhancedStatus(response),
                client.Refused.Count>0?"relay_reply":null);
        }
        catch(NoRecipientAcceptedException) { return Result(RecipientState.Deferred,null,null,"relay_reply"); }
        catch(SmtpCommandException ex) when(SmtpReplyClassifier.Classify((int)ex.StatusCode)
            is { } state && state!=RecipientState.Accepted)
        {
            // A refused sender says nothing about a recipient's mailbox.
            var enhanced=SmtpReplyClassifier.EnhancedStatus(ex.Message);
            if(ex.ErrorCode==SmtpErrorCode.SenderNotAccepted && SmtpReplyClassifier.AboutMailbox(enhanced)) enhanced=null;
            return Result(state,(int)ex.StatusCode,enhanced,"relay_reply");
        }
        catch(Exception)
        {
            // No exception details, addresses, credentials or raw SMTP replies leave this method.
            return Result(boundary.Started?RecipientState.Uncertain:RecipientState.Deferred,null,null,"connection_lost");
        }
    }

    private static DeliveryResult Unsent(DeliveryRequest request,RecipientState state,string reason,int? code=null,
        string? enhanced=null) =>
        new(false,request.Recipients.Select(address=>new RecipientOutcome(address,state,code,enhanced)).ToArray(),reason);

    private static string SetupReason(Exception exception,bool authenticating) => exception switch
    {
        DestinationException { Failure: DestinationFailure.Dns } => "dns_failed",
        DestinationException { Failure: DestinationFailure.Address } => "address_not_allowed",
        SslHandshakeException => "tls_failed",
        AuthenticationException => "auth_failed",
        // STARTTLS or AUTH is not offered.
        NotSupportedException => authenticating?"auth_failed":"tls_failed",
        SmtpCommandException => authenticating?"auth_failed":"relay_reply",
        OperationCanceledException or TimeoutException => "timeout",
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain } => "dns_failed",
        _ => "connect_failed"
    };

    // A submitted 8-bit message cannot be re-encoded without breaking its signature (RFC 6152).
    internal static bool CanCarry(SmtpClient client,MimeMessage message) =>
        message is not StoredMimeMessage { EightBit: true } || client.Capabilities.HasFlag(SmtpCapabilities.EightBitMime);

    /// <summary>A message as MailKit sends it. It reads what it was loaded from, so both end together.</summary>
    internal sealed class Wire(MimeMessage message,long length,Stream? view,byte[]? copy) : IDisposable
    {
        public MimeMessage Message => message;
        public long Length => length;

        public void Dispose()
        {
            message.Dispose();
            view?.Dispose();
            if(copy is not null) CryptographicOperations.ZeroMemory(copy);
        }
    }

    // Only the exact composed or stored representation, signed, is offered to a relay.
    internal static async Task<Wire?> LoadAsync(DeliveryRequest request,FormatOptions format,CancellationToken ct)
    {
        var envelope=request.Email.Envelope;
        if(request.Recipients.Count==0 || request.Recipients.Any(x=>!envelope.Recipients.Contains(x,StringComparer.Ordinal)))
            return null;
        if(envelope.Stored)
        {
            var bytes=request.Email.CopyMime();
            if(LoadStored(bytes,envelope) is { } stored) return new(stored,bytes.Length,null,bytes);
            CryptographicOperations.ZeroMemory(bytes);
            return null;
        }
        // Parsed where it is: a large message is never held whole.
        var view=request.Email.Open();
        MimeMessage? message=null;
        var loaded=false;
        try
        {
            if(!await IsSevenBitWireAsync(view,ct)) return null;
            view.Position=0;
            message=await MimeMessage.LoadAsync(view,persistent:true,ct);
            if(!MatchesEnvelope(message,envelope) || !await MatchesBodyAsync(message.Body,envelope,ct)) return null;
            // Do not hand a representation to SMTP that already changed during parsing.
            using var expected=request.Email.Open();
            using var comparison=new Comparison(expected);
            await message.WriteToAsync(format,comparison,ct);
            if(!comparison.Same) return null;
            loaded=true;
            return new(message,view.Length,view,null);
        }
        catch(FormatException) { return null; }
        finally
        {
            if(!loaded)
            {
                message?.Dispose();
                view.Dispose();
            }
        }
    }

    // The submitted header was checked at acceptance; here only what a signature, one author and no Bcc require.
    private static MimeMessage? LoadStored(byte[] bytes,OutboundEnvelope envelope)
    {
        var message=StoredMime.Load(bytes);
        if(message is not null && message.Headers.Count(h=>h.Id==HeaderId.DkimSignature)==1 &&
            message.Headers.All(h=>h.Id is not (HeaderId.Bcc or HeaderId.ResentBcc)) &&
            string.Equals(StoredMime.Author(message),envelope.From,StringComparison.OrdinalIgnoreCase)) return message;
        message?.Dispose();
        return null;
    }

    internal sealed class NoRecipientAcceptedException : Exception;

    // MailKit's SMTP extension hooks are intentionally scoped to this one client and send.
    // The envelope identifier is separate from Message-ID and never inserted into signed MIME headers.
    internal sealed class SessionClient(IProtocolLogger logger) : SmtpClient(logger)
    {
        public Guid? EnvelopeId {get;set;}
        public Dictionary<MailboxAddress,(RecipientState State,int Code,string? Enhanced)> Refused {get;}=
            new(ReferenceEqualityComparer.Instance);

        protected override string? GetEnvelopeId(MimeMessage message)=>EnvelopeId?.ToString("N");
        protected override DeliveryStatusNotification? GetDeliveryStatusNotifications(MimeMessage message,MailboxAddress mailbox)=>
            EnvelopeId.HasValue?DeliveryStatusNotification.Failure | DeliveryStatusNotification.Delay:null;

        // One refused recipient does not stop the others (002-FR-014).
        protected override void OnRecipientNotAccepted(MimeMessage message,MailboxAddress mailbox,SmtpResponse response)
        {
            var code=(int)response.StatusCode;
            var state=SmtpReplyClassifier.Classify(code);
            Refused[mailbox]=(state is null or RecipientState.Accepted?RecipientState.Deferred:state.Value,code,
                SmtpReplyClassifier.EnhancedStatus(response.Response));
        }

        protected override void OnNoRecipientsAccepted(MimeMessage message)=>throw new NoRecipientAcceptedException();
    }

    // Nothing is stored or written anywhere: it only notices that the server asked for the message data.
    internal sealed class DataBoundary : IProtocolLogger
    {
        private readonly LinePrefix ready=new("354"),chunk=new("BDAT ");
        public bool Started {get;private set;}
        public IAuthenticationSecretDetector? AuthenticationSecretDetector {get;set;}
        public void LogConnect(Uri uri) { }
        public void LogClient(byte[] buffer,int offset,int count) => Started|=chunk.Feed(buffer.AsSpan(offset,count));
        public void LogServer(byte[] buffer,int offset,int count) => Started|=ready.Feed(buffer.AsSpan(offset,count));
        public void Dispose() { }
    }

    private sealed class LinePrefix(string prefix)
    {
        private int position;
        private bool matching=true;

        public bool Feed(ReadOnlySpan<byte> bytes)
        {
            var found=false;
            foreach(var value in bytes)
            {
                if(value=='\n') { position=0; matching=true; continue; }
                if(!matching) continue;
                if(value!=prefix[position]) matching=false;
                else if(++position==prefix.Length) { found=true; matching=false; }
            }
            return found;
        }
    }

    private static async Task<bool> IsSevenBitWireAsync(Stream wire,CancellationToken ct)
    {
        var buffer=new byte[64*1024];
        var lineLength=0;
        bool carriage=false,ended=false;
        int read;
        while((read=await wire.ReadAsync(buffer,ct))>0)
        {
            for(var i=0;i<read;i++)
            {
                var b=buffer[i];
                if(carriage)
                {
                    if(b!=10) return false;
                    carriage=false;
                    ended=true;
                    lineLength=0;
                    continue;
                }
                ended=false;
                if(b==13)
                {
                    if(lineLength>998) return false;
                    carriage=true;
                }
                else
                {
                    if(b!=9 && b is <32 or >126) return false;
                    lineLength++;
                }
            }
        }
        return ended;
    }

    // What is written must be the message, byte for byte.
    private sealed class Comparison(Stream expected) : Stream
    {
        private readonly byte[] scratch=new byte[64*1024];
        private bool differs;

        public bool Same => !differs && expected.Position==expected.Length;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => expected.Position;
        public override long Position { get => expected.Position; set => throw new NotSupportedException(); }

        public override void Write(ReadOnlySpan<byte> written)
        {
            while(!differs && !written.IsEmpty)
            {
                var count=expected.Read(scratch,0,Math.Min(scratch.Length,written.Length));
                if(count==0 || !written[..count].SequenceEqual(scratch.AsSpan(0,count))) differs=true;
                else written=written[count..];
            }
        }

        public override void Write(byte[] buffer,int offset,int count) => Write(buffer.AsSpan(offset,count));
        public override Task WriteAsync(byte[] buffer,int offset,int count,CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset,count),cancellationToken).AsTask();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,CancellationToken cancellationToken=default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer,int offset,int count) => throw new NotSupportedException();
        public override long Seek(long offset,SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    // The composed body alone, or in multipart/mixed followed by exactly the accepted files.
    private static async Task<bool> MatchesBodyAsync(MimeEntity? body,OutboundEnvelope envelope,CancellationToken ct)
    {
        if(envelope.Attachments.Count==0) return IsComposedBody(body);
        if(body is not Multipart mixed || !mixed.ContentType.IsMimeType("multipart","mixed") || !IsPlainContainer(mixed) ||
            mixed.Count!=envelope.Attachments.Count+1 || !IsComposedBody(mixed[0])) return false;
        for(var i=0;i<envelope.Attachments.Count;i++)
            if(mixed[i+1] is not MimePart part || !await IsAttachmentAsync(part,envelope.Attachments[i],ct)) return false;
        return true;
    }

    private static bool IsPlainContainer(Multipart parts) =>
        string.IsNullOrEmpty(parts.Preamble) && string.IsNullOrEmpty(parts.Epilogue) &&
        parts.Headers.Count==1 && parts.Headers[0].Id==HeaderId.ContentType;

    // The declared name and type, and the content itself: what is decoded has the accepted length and digest.
    private static async Task<bool> IsAttachmentAsync(MimePart part,AttachmentDescriptor descriptor,CancellationToken ct)
    {
        if(part.Headers.Count!=3 || part.ContentTransferEncoding!=ContentEncoding.Base64 || part.Content is null ||
            part.Headers.Count(h=>h.Id==HeaderId.ContentType)!=1 ||
            part.Headers.Count(h=>h.Id==HeaderId.ContentTransferEncoding)!=1 ||
            !string.Equals(part.ContentType.MimeType,descriptor.MediaType,StringComparison.OrdinalIgnoreCase) ||
            part.ContentType.Parameters.Count!=0 ||
            part.ContentDisposition is not { Disposition: ContentDisposition.Attachment, Parameters.Count: 1 } disposition ||
            !string.Equals(disposition.FileName,descriptor.FileName,StringComparison.Ordinal)) return false;
        using var digest=new DigestStream();
        await part.Content.DecodeToAsync(digest,ct);
        return digest.Length==descriptor.Length && digest.Hex()==descriptor.Sha256;
    }

    private sealed class DigestStream : Stream
    {
        private readonly IncrementalHash hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private long length;

        public string Hex() => Convert.ToHexStringLower(hash.GetCurrentHash());
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => length;
        public override long Position { get => length; set => throw new NotSupportedException(); }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            hash.AppendData(buffer);
            length+=buffer.Length;
        }

        public override void Write(byte[] buffer,int offset,int count) => Write(buffer.AsSpan(offset,count));
        public override Task WriteAsync(byte[] buffer,int offset,int count,CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset,count),cancellationToken).AsTask();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,CancellationToken cancellationToken=default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer,int offset,int count) => throw new NotSupportedException();
        public override long Seek(long offset,SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if(disposing) hash.Dispose();
            base.Dispose(disposing);
        }
    }

    private static bool MatchesEnvelope(MimeMessage message,OutboundEnvelope envelope)
    {
        // A signature header is required, not independently verified here.
        // The trusted current-key signer and authorization/lease gate are separate prerequisites.
        List<string> required=["From","To","Subject","Date","Message-Id","MIME-Version","DKIM-Signature"];
        if(envelope.Cc.Count>0) required.Add("Cc");
        if(envelope.ReplyTo.Count>0) required.Add("Reply-To");
        if(envelope.ListUnsubscribe is not null) required.Add("List-Unsubscribe");
        if(envelope.OneClick) required.Add("List-Unsubscribe-Post");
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
            !IsAddressList(message.ReplyTo,envelope.ReplyTo) ||
            envelope.ListUnsubscribe is { } unsubscribe &&
                !string.Equals(message.Headers[HeaderId.ListUnsubscribe]?.Trim(),unsubscribe,StringComparison.Ordinal) ||
            envelope.OneClick && !string.Equals(message.Headers[HeaderId.ListUnsubscribePost]?.Trim(),
                UnsubscribeHeaders.OneClick,StringComparison.Ordinal))
            return false;
        return true;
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
