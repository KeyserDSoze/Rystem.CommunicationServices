using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MimeKit;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class MailKitEmailTransportTests
{
    [Theory]
    [InlineData("",587,1)]
    [InlineData("smtp://relay.example.net",587,1)]
    [InlineData("relay.example.net\r\n",587,1)]
    [InlineData("relay.example.net",0,1)]
    [InlineData("relay.example.net",65536,1)]
    [InlineData("relay.example.net",587,0)]
    public void Invalid_relay_options_are_rejected(string host,int port,int tls)
        => Assert.Throws<ArgumentException>(()=>new SmtpRelayOptions(host,port,(SmtpRelayTls)tls));

    [Fact]
    public void Relay_credentials_are_paired_and_redacted()
    {
        Assert.Throws<ArgumentException>(()=>new SmtpRelayOptions("relay.example.net",587,SmtpRelayTls.StartTls,"secret-user"));
        Assert.Throws<ArgumentException>(()=>new SmtpRelayOptions("relay.example.net",587,SmtpRelayTls.StartTls,password:"secret-password"));
        var options=new SmtpRelayOptions("relay.example.net",465,SmtpRelayTls.ImplicitTls,"secret-user","secret-password");
        foreach(var text in new[] {options.ToString(),JsonSerializer.Serialize(options)})
        {
            Assert.DoesNotContain("secret-user",text,StringComparison.Ordinal);
            Assert.DoesNotContain("secret-password",text,StringComparison.Ordinal);
            Assert.DoesNotContain("relay.example.net",text,StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("Synthetic body",null)]
    [InlineData(null,"<p>Synthetic body</p>")]
    [InlineData("Synthetic body","<p>Synthetic body è</p>")]
    public async Task Composed_content_variants_reach_the_relay(string? text,string? html)
    {
        var (_,signed)=CreateMessage(text,html);
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        var transport=new MailKitEmailTransport(new("127.0.0.1",((IPEndPoint)listener.LocalEndpoint).Port,SmtpRelayTls.StartTls));
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var send=SendAsync(transport,signed,timeout.Token);
        var accept=listener.AcceptTcpClientAsync(timeout.Token).AsTask();
        Assert.Same(accept,await Task.WhenAny(accept,send));
        (await accept).Dispose();
        AssertUnsent(await send,RecipientState.Deferred,"connect_failed");
    }

    [Fact]
    public async Task Unexpected_mime_structures_are_rejected_before_connection()
    {
        var (_,signed)=CreateMessage("Synthetic body","<p>Synthetic body</p>");
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        var transport=new MailKitEmailTransport(new("127.0.0.1",((IPEndPoint)listener.LocalEndpoint).Port,SmtpRelayTls.StartTls));
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Action<MimeMessage>[] changes=
        [
            message=>{ var parts=(Multipart)message.Body!; var first=parts[0]; parts.RemoveAt(0); parts.Add(first); },
            message=>((Multipart)message.Body!).RemoveAt(1),
            message=>((Multipart)message.Body!).Add(new TextPart("plain"){Text="extra",ContentTransferEncoding=ContentEncoding.Base64}),
            message=>((Multipart)message.Body!).ContentType.MediaSubtype="mixed",
            message=>((Multipart)message.Body!)[1].Headers.Add("X-Extra","1"),
            message=>((MimePart)((Multipart)message.Body!)[1]).ContentTransferEncoding=ContentEncoding.QuotedPrintable,
            message=>((Multipart)message.Body!)[1].ContentDisposition=new ContentDisposition(ContentDisposition.Attachment),
            message=>((Multipart)message.Body!).Preamble="hidden",
            message=>((Multipart)message.Body!).Epilogue="hidden",
            message=>message.Body=((Multipart)message.Body!)[1] is TextPart html
                ?new TextPart("enriched"){Text=html.Text,ContentTransferEncoding=ContentEncoding.Base64}
                :message.Body
        ];
        var format=FormatOptions.Default.Clone();
        format.NewLineFormat=NewLineFormat.Dos;
        format.EnsureNewLine=true;
        foreach(var change in changes)
        {
            using var message=MimeMessage.Load(new MemoryStream(signed.CopyMime()));
            change(message);
            using var output=new MemoryStream();
            message.WriteTo(format,output);
            AssertUnsent(await SendAsync(transport,signed.WithSignedMime(output.ToArray()),timeout.Token),RecipientState.Failed,"invalid_message");
            Assert.False(listener.Pending());
        }
    }

    [Theory]
    [InlineData(true,true,true)]
    [InlineData(true,false,false)]
    [InlineData(false,true,false)]
    [InlineData(false,false,true)]
    [InlineData(false,false,false,"bücher.example")]
    [InlineData(true,true,true,"bücher.example")]
    public async Task Composed_address_roles_reach_the_relay(bool cc,bool bcc,bool replyTo,string domain="example.org")
    {
        var (_,signed)=CreateMessage(cc:cc?["copy@"+domain]:null,bcc:bcc?["hidden@"+domain]:null,
            replyTo:replyTo?["replies@"+domain]:null,to:"recipient@"+domain);
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        var transport=new MailKitEmailTransport(new("127.0.0.1",((IPEndPoint)listener.LocalEndpoint).Port,SmtpRelayTls.StartTls));
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var send=SendAsync(transport,signed,timeout.Token);
        var accept=listener.AcceptTcpClientAsync(timeout.Token).AsTask();
        Assert.Same(accept,await Task.WhenAny(accept,send));
        (await accept).Dispose();
        AssertUnsent(await send,RecipientState.Deferred,"connect_failed");
    }

    [Theory]
    [InlineData("bücher.test")]
    [InlineData("mail.bücher.test")]
    public async Task Composed_and_signed_sender_on_an_internationalized_domain_reaches_the_relay(string domain)
    {
        var (_,signed)=CreateMessage(senderDomain:domain);
        Assert.EndsWith(".test",signed.Envelope.From,StringComparison.Ordinal);
        Assert.Contains("@xn--",signed.Envelope.From.Replace("@mail.","@",StringComparison.Ordinal),StringComparison.Ordinal);
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        var transport=new MailKitEmailTransport(new("127.0.0.1",((IPEndPoint)listener.LocalEndpoint).Port,SmtpRelayTls.StartTls));
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var send=SendAsync(transport,signed,timeout.Token);
        var accept=listener.AcceptTcpClientAsync(timeout.Token).AsTask();
        Assert.Same(accept,await Task.WhenAny(accept,send));
        (await accept).Dispose();
        AssertUnsent(await send,RecipientState.Deferred,"connect_failed");
    }

    [Theory]
    [InlineData("Acme Billing")]
    [InlineData("Acme, Inc. \"Billing\" \\ Co")]
    [InlineData("Ufficio  Fatturazione \u2013 Citt\u00e0")]
    [InlineData("\u65e5\u672c\u8a9e\u306e\u9001\u4fe1\u8005\u65e5\u672c\u8a9e\u306e\u9001\u4fe1\u8005\u65e5\u672c\u8a9e\u306e\u9001\u4fe1\u8005\u65e5\u672c\u8a9e\u306e\u9001\u4fe1\u8005")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public async Task Composed_and_signed_sender_names_reach_the_relay(string name)
    {
        var (_,signed)=CreateMessage(displayName:name);
        Assert.Equal(name,signed.Envelope.FromDisplayName);
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        var transport=new MailKitEmailTransport(new("127.0.0.1",((IPEndPoint)listener.LocalEndpoint).Port,SmtpRelayTls.StartTls));
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var send=SendAsync(transport,signed,timeout.Token);
        var accept=listener.AcceptTcpClientAsync(timeout.Token).AsTask();
        Assert.Same(accept,await Task.WhenAny(accept,send));
        (await accept).Dispose();
        AssertUnsent(await send,RecipientState.Deferred,"connect_failed");
    }

    [Theory]
    [InlineData("Acme Billing")]
    [InlineData(null)]
    public async Task Only_the_configured_sender_name_is_accepted(string? configured)
    {
        var (_,signed)=CreateMessage(displayName:configured);
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        var transport=new MailKitEmailTransport(new("127.0.0.1",((IPEndPoint)listener.LocalEndpoint).Port,SmtpRelayTls.StartTls));
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        string?[] names=["Other Name","acme billing","Acme Billing Ltd","billing@other.example",configured is null?"Acme Billing":""];
        var format=FormatOptions.Default.Clone();
        format.NewLineFormat=NewLineFormat.Dos;
        format.EnsureNewLine=true;
        foreach(var name in names)
        {
            using var message=MimeMessage.Load(new MemoryStream(signed.CopyMime()));
            message.From.Clear();
            message.From.Add(new MailboxAddress(name,signed.Envelope.From));
            using var output=new MemoryStream();
            message.WriteTo(format,output);
            AssertUnsent(await SendAsync(transport,signed.WithSignedMime(output.ToArray()),timeout.Token),RecipientState.Failed,"invalid_message");
            Assert.False(listener.Pending());
        }
    }

    [Fact]
    public async Task Long_address_lists_reach_the_relay()
    {
        var local=new string('a',64);
        var domain=string.Join('.',Enumerable.Repeat(new string('b',60),3))+".example";
        string[] Many(string prefix,int count)=>Enumerable.Range(0,count).Select(i=>$"{prefix}{i}{local[3..]}@{domain}").ToArray();
        var (_,signed)=CreateMessage(cc:Many("c",10),bcc:Many("b",9),replyTo:Many("r",5));
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        var transport=new MailKitEmailTransport(new("127.0.0.1",((IPEndPoint)listener.LocalEndpoint).Port,SmtpRelayTls.StartTls));
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var send=SendAsync(transport,signed,timeout.Token);
        var accept=listener.AcceptTcpClientAsync(timeout.Token).AsTask();
        Assert.Same(accept,await Task.WhenAny(accept,send));
        (await accept).Dispose();
        AssertUnsent(await send,RecipientState.Deferred,"connect_failed");
    }

    [Fact]
    public async Task Altered_address_headers_are_rejected_before_connection()
    {
        var (_,signed)=CreateMessage(cc:["copy@example.org"],bcc:["hidden@example.net"],replyTo:["replies@example.net"]);
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        var transport=new MailKitEmailTransport(new("127.0.0.1",((IPEndPoint)listener.LocalEndpoint).Port,SmtpRelayTls.StartTls));
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        static MailboxAddress Address(string value,string name="")=>new(name,value);
        Action<MimeMessage>[] changes=
        [
            message=>message.Bcc.Add(Address("hidden@example.net")),
            message=>message.Cc.Add(Address("hidden@example.net")),
            message=>message.To.Add(Address("hidden@example.net")),
            message=>message.ReplyTo.Add(Address("hidden@example.net")),
            message=>message.Cc.Clear(),
            message=>message.ReplyTo.Clear(),
            message=>{ message.To.Add(message.Cc[0]); message.Cc.Clear(); },
            message=>{ message.Cc.Clear(); message.Cc.Add(Address("other@example.org")); },
            message=>{ message.Cc.Clear(); message.Cc.Add(Address("copy@example.org","hidden@example.net")); },
            message=>{ message.To.Clear(); message.To.Add(Address("recipient@example.org","hidden@example.net")); },
            message=>{ message.ReplyTo.Clear(); message.ReplyTo.Add(Address("replies@example.net","hidden@example.net")); },
            message=>message.Headers.Add("Cc","copy@example.org"),
            message=>message.Headers.Add("Resent-Bcc","hidden@example.net")
        ];
        var format=FormatOptions.Default.Clone();
        format.NewLineFormat=NewLineFormat.Dos;
        format.EnsureNewLine=true;
        foreach(var change in changes)
        {
            using var message=MimeMessage.Load(new MemoryStream(signed.CopyMime()));
            change(message);
            using var output=new MemoryStream();
            message.WriteTo(format,output);
            AssertUnsent(await SendAsync(transport,signed.WithSignedMime(output.ToArray()),timeout.Token),RecipientState.Failed,"invalid_message");
            Assert.False(listener.Pending());
        }
        // MailKit omits Bcc fields when it rewrites a message; inject the header as bytes too.
        var wire=Encoding.ASCII.GetString(signed.CopyMime());
        AssertUnsent(await SendAsync(transport,
            signed.WithSignedMime(Encoding.ASCII.GetBytes("Bcc: hidden@example.net\r\n"+wire)),timeout.Token),
            RecipientState.Failed,"invalid_message");
        Assert.False(listener.Pending());
    }

    // None of these sessions may reach the handoff fence.
    private static Task<DeliveryResult> SendAsync(MailKitEmailTransport transport,OutboundEmail email,CancellationToken ct) =>
        transport.DeliverAsync(new(email,null,email.Envelope.Recipients),
            _=>throw new InvalidOperationException("The fence must not be reached."),ct);

    private static void AssertUnsent(DeliveryResult result,RecipientState state,string reason)
    {
        Assert.False(result.HandedOff);
        Assert.Equal(reason,result.Reason);
        Assert.NotEmpty(result.Recipients);
        Assert.All(result.Recipients,x=>Assert.Equal(state,x.State));
    }

    private static (OutboundEmail Unsigned,OutboundEmail Signed) CreateMessage(string? text="Synthetic body",string? html=null,
        string[]? cc=null,string[]? bcc=null,string[]? replyTo=null,string to="recipient@example.org",string senderDomain="mail.test",
        string? displayName=null)
    {
        var tenant=Guid.NewGuid();
        var sender=Guid.NewGuid();
        var ascii=DomainName.Normalize(senderDomain)!;
        var fence=new ApiKeySendFence(tenant,Guid.NewGuid(),sender,Guid.NewGuid(),"sender@"+ascii,
            ascii,0,0,0,null,null);
        var submission=EmailSubmission.TryCreate(sender,fence.Address,[to],"Synthetic test",text,html,"test",cc,bcc,replyTo)!;
        var lease=new OutboxLease(new(tenant,Guid.NewGuid(),Guid.NewGuid()),DateTimeOffset.UtcNow.AddMinutes(2),1,fence,submission,displayName);
        var unsigned=new MimeKitEmailComposer(new DomainAdmissionPolicy(allowTestDomains:true)).Compose(lease,DateTimeOffset.UtcNow)!;
        using var protector=new DkimKeyProtector("test-kek",RandomNumberGenerator.GetBytes(32));
        var identity=new DkimKeyIdentity(tenant,fence.DomainId,Guid.NewGuid(),fence.DomainName);
        var signed=new DkimMimeSigner(protector).Sign(unsigned.CopyMime(),protector.Generate(identity),identity,fence.Address);
        return (unsigned,unsigned.WithSignedMime(signed));
    }

    [Fact]
    public async Task Unsigned_mismatched_and_noncanonical_wire_are_rejected_before_connection()
    {
        var (unsigned,signed)=CreateMessage();
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        var transport=new MailKitEmailTransport(new("127.0.0.1",((IPEndPoint)listener.LocalEndpoint).Port,SmtpRelayTls.StartTls));
        var wire=Encoding.ASCII.GetString(signed.CopyMime());
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        foreach(var invalid in new[] { unsigned,
            signed.WithSignedMime(Encoding.ASCII.GetBytes(wire.Replace("recipient@example.org","other@example.org",StringComparison.Ordinal))),
            signed.WithSignedMime(Encoding.ASCII.GetBytes("Bcc: hidden@example.org\r\n"+wire)),
            signed.WithSignedMime(Encoding.ASCII.GetBytes(wire.Replace("\r\n","\n",StringComparison.Ordinal))) })
        {
            AssertUnsent(await SendAsync(transport,invalid,timeout.Token),RecipientState.Failed,"invalid_message");
            Assert.False(listener.Pending());
        }
    }

    [Fact]
    public async Task Mandatory_starttls_refuses_plaintext_relay_without_sending_message_or_credentials()
    {
        var (_,signed)=CreateMessage();
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var transport=new MailKitEmailTransport(new("127.0.0.1",((IPEndPoint)listener.LocalEndpoint).Port,
            SmtpRelayTls.StartTls,"synthetic-user","synthetic-password"));
        var send=SendAsync(transport,signed,timeout.Token);
        using var peer=await listener.AcceptTcpClientAsync(timeout.Token);
        await using var stream=peer.GetStream();
        using var reader=new StreamReader(stream,Encoding.ASCII,leaveOpen:true);
        using var writer=new StreamWriter(stream,Encoding.ASCII,leaveOpen:true){NewLine="\r\n",AutoFlush=true};
        await writer.WriteLineAsync("220 localhost ESMTP".AsMemory(),timeout.Token);
        var hello=await reader.ReadLineAsync(timeout.Token);
        Assert.StartsWith("EHLO ",hello,StringComparison.OrdinalIgnoreCase);
        await writer.WriteLineAsync("250 localhost".AsMemory(),timeout.Token);
        AssertUnsent(await send.WaitAsync(timeout.Token),RecipientState.Deferred,"tls_failed");
        Assert.Null(await reader.ReadLineAsync(timeout.Token));
    }

    [Fact]
    public async Task Cancelled_transport_has_sent_nothing_and_is_deferred()
    {
        var (_,signed)=CreateMessage();
        using var cancellation=new CancellationTokenSource();
        cancellation.Cancel();
        var transport=new MailKitEmailTransport(new("127.0.0.1",465,SmtpRelayTls.ImplicitTls));
        AssertUnsent(await SendAsync(transport,signed,cancellation.Token),RecipientState.Deferred,"timeout");
    }
}
