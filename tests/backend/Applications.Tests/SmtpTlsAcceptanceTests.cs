using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class SmtpTlsAcceptanceTests
{
    [Theory]
    [InlineData(SmtpRelayTls.StartTls,"smtp-starttls",false,true,"text")]
    [InlineData(SmtpRelayTls.ImplicitTls,"smtp-implicit",false,true,"text")]
    [InlineData(SmtpRelayTls.StartTls,"smtp-dsn",true,true,"text")]
    [InlineData(SmtpRelayTls.StartTls,"smtp-dsn-denied",true,false,"text")]
    [InlineData(SmtpRelayTls.StartTls,"smtp-html",false,true,"html")]
    [InlineData(SmtpRelayTls.StartTls,"smtp-alternative",false,true,"both")]
    [InlineData(SmtpRelayTls.StartTls,"smtp-roles",true,true,"roles")]
    [InlineData(SmtpRelayTls.StartTls,"smtp-idn",false,true,"idn")]
    [InlineData(SmtpRelayTls.ImplicitTls,"smtp-name",false,true,"name")]
    [InlineData(SmtpRelayTls.StartTls,"smtp-name-unicode",true,true,"name-unicode")]
    public async Task Trusted_tls_relay_receives_exact_signed_wire(SmtpRelayTls mode,string fixture,bool dsn,bool advertiseDsn,string content)
    {
        // The isolated lab installs an ephemeral trusted loopback certificate.
        // Its independent verifier requires both exported fixtures, so CI cannot silently skip this test.
        var certificatePath=Environment.GetEnvironmentVariable("SMTP_TLS_PFX");
        if (certificatePath is null) return;
        var directory=Environment.GetEnvironmentVariable("DKIM_FIXTURE_DIR")
            ?? throw new InvalidOperationException("SMTP acceptance fixture directory is required.");
        using var certificate=X509CertificateLoader.LoadPkcs12FromFile(certificatePath,"synthetic-lab");
        var tenant=Guid.NewGuid();
        var sender=Guid.NewGuid();
        var idn=content=="idn";
        var domain=DomainName.Normalize(idn?"bücher.test":"mail.test")!;
        var fence=new ApiKeySendFence(tenant,Guid.NewGuid(),sender,Guid.NewGuid(),"sender@"+domain,
            domain,0,0,0,null,null);
        var roles=content=="roles";
        var submission=EmailSubmission.TryCreate(sender,fence.Address,
            idn?["first@bücher.example","second@example.net"]:["first@example.org","second@example.net"],
            "Synthetic SMTP acceptance",
            content=="html"?null:"Synthetic body\n.Second line è",
            content=="text"?null:"<p>Synthetic body</p>\n<p>.Second line è</p>","smtp-test",
            roles?["copy@example.org"]:null,roles?["hidden@example.net","secret@example.org"]:null,
            roles?["replies@example.net"]:null)!;
        var displayName=content switch
        {
            "name"=>"Acme, Inc. \"Billing\" \\ Support",
            "name-unicode"=>"Ufficio Fatturazione \u2013 Citt\u00e0 di Forl\u00ec, societ\u00e0 per azioni  \u65e5\u672c",
            _=>null
        };
        var lease=new OutboxLease(new(tenant,Guid.NewGuid(),Guid.NewGuid()),DateTimeOffset.UtcNow.AddMinutes(2),1,fence,submission,displayName);
        var unsigned=new MimeKitEmailComposer(new DomainAdmissionPolicy(allowTestDomains:true)).Compose(lease,DateTimeOffset.UtcNow);
        Assert.NotNull(unsigned);
        using var protector=new DkimKeyProtector("test-kek",RandomNumberGenerator.GetBytes(32));
        var identity=new DkimKeyIdentity(tenant,fence.DomainId,Guid.NewGuid(),fence.DomainName);
        var key=protector.Generate(identity);
        var signed=unsigned.WithSignedMime(new DkimMimeSigner(protector).Sign(unsigned.CopyMime(),key,identity,fence.Address));

        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(25));
        // Even when DSN mode is disabled the real dispatcher carries a feedback UUID.
        var token=Guid.NewGuid();
        var capture=ReceiveAsync(listener,certificate,mode,signed.Envelope,dsn,advertiseDsn,token,timeout.Token);
        var transport=new MailKitEmailTransport(new("127.0.0.1",((IPEndPoint)listener.LocalEndpoint).Port,mode,
            dsnReturnPath:dsn?"feedback@lab.test":null));
        var send=transport.DeliverAsync(new(signed,null,signed.Envelope.Recipients),
            _=>Task.FromResult<HandoffGrant?>(new(token,signed.Envelope.Recipients)),timeout.Token);
        await Task.WhenAll(send,capture);
        var received=await capture;
        if(dsn && !advertiseDsn)
        {
            // Without the extension nothing is offered, so the message stays deliverable.
            Assert.Equal((false,"dsn_unsupported"),((await send).HandedOff,(await send).Reason));
            Assert.Empty(received);
            return;
        }
        Assert.All((await send).Recipients,x=>Assert.Equal(RecipientState.Accepted,x.State));
        Assert.NotEmpty((await send).Recipients);
        Assert.Equal(signed.CopyMime(),received);
        var wire=Encoding.ASCII.GetString(received);
        Assert.DoesNotContain(token.ToString("N"),wire,StringComparison.OrdinalIgnoreCase);
        if(displayName is not null)
        {
            using var delivered=MimeKit.MimeMessage.Load(new MemoryStream(received));
            var from=Assert.Single(delivered.From.Mailboxes);
            Assert.Equal(displayName,from.Name);
            Assert.Equal(fence.Address,from.Address);
        }
        if(idn)
        {
            Assert.Equal("sender@xn--bcher-kva.test",signed.Envelope.From);
            Assert.Contains("\r\nFrom: sender@xn--bcher-kva.test\r\n","\r\n"+wire,StringComparison.Ordinal);
        }
        if(roles)
        {
            // ReceiveAsync required one RCPT TO per envelope recipient before DATA.
            Assert.Equal(new[]{"first@example.org","second@example.net","copy@example.org","hidden@example.net","secret@example.org"},
                signed.Envelope.Recipients);
            Assert.Contains("\r\nCc: copy@example.org\r\n",wire,StringComparison.Ordinal);
            Assert.Contains("\r\nReply-To: replies@example.net\r\n",wire,StringComparison.Ordinal);
            foreach(var hidden in new[]{"\r\nBcc:","hidden@","secret@"})
                Assert.DoesNotContain(hidden,wire,StringComparison.OrdinalIgnoreCase);
        }
        Directory.CreateDirectory(directory);
        await File.WriteAllBytesAsync(Path.Combine(directory,fixture+".eml"),received,timeout.Token);
        await File.WriteAllTextAsync(Path.Combine(directory,fixture+".owner"),identity.TxtName,timeout.Token);
        await File.WriteAllTextAsync(Path.Combine(directory,fixture+".txt"),key.PublicKey.TxtValue,timeout.Token);
    }

    internal static async Task<byte[]> ReceiveAsync(TcpListener listener,X509Certificate2 certificate,SmtpRelayTls mode,
        OutboundEnvelope envelope,bool dsn,bool advertiseDsn,Guid token,CancellationToken ct)
    {
        using var peer=await listener.AcceptTcpClientAsync(ct);
        await using var network=peer.GetStream();
        if (mode==SmtpRelayTls.StartTls)
        {
            using var reader=new StreamReader(network,Encoding.ASCII,leaveOpen:true);
            using var writer=Writer(network);
            await Reply(writer,"220 localhost ESMTP",ct);
            Assert.StartsWith("EHLO ",await reader.ReadLineAsync(ct),StringComparison.OrdinalIgnoreCase);
            await Reply(writer,"250-localhost\r\n250 STARTTLS",ct);
            Assert.Equal("STARTTLS",await reader.ReadLineAsync(ct),ignoreCase:true);
            await Reply(writer,"220 Ready to start TLS",ct);
        }
        await using var tls=new SslStream(network,leaveInnerStreamOpen:true);
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate=certificate,
            EnabledSslProtocols=SslProtocols.Tls12 | SslProtocols.Tls13
        },ct);
        Assert.True(tls.IsEncrypted);
        using var secureReader=new StreamReader(tls,Encoding.ASCII,leaveOpen:true);
        using var secureWriter=Writer(tls);
        if(mode==SmtpRelayTls.ImplicitTls) await Reply(secureWriter,"220 localhost ESMTP",ct);
        Assert.StartsWith("EHLO ",await secureReader.ReadLineAsync(ct),StringComparison.OrdinalIgnoreCase);
        await Reply(secureWriter,dsn && advertiseDsn?"250-localhost\r\n250 DSN":"250 localhost",ct);
        var mail=await secureReader.ReadLineAsync(ct);
        if(dsn && !advertiseDsn)
        {
            if(mail is not null)
            {
                Assert.Equal("QUIT",mail,ignoreCase:true);
                await Reply(secureWriter,"221 Goodbye",ct);
            }
            return [];
        }
        Assert.NotNull(mail);
        if(dsn)
        {
            Assert.StartsWith("MAIL FROM:<feedback@lab.test> ",mail,StringComparison.OrdinalIgnoreCase);
            var parameters=mail.Split(' ',StringSplitOptions.RemoveEmptyEntries);
            Assert.Contains("ENVID="+token.ToString("N"),parameters);
            Assert.Contains("RET=HDRS",parameters);
        }
        else Assert.Equal("MAIL FROM:<"+envelope.From+">",mail);
        await Reply(secureWriter,"250 OK",ct);
        foreach(var recipient in envelope.Recipients)
        {
            var rcpt=await secureReader.ReadLineAsync(ct);
            if(dsn)
            {
                Assert.NotNull(rcpt);
                Assert.StartsWith("RCPT TO:<"+recipient+"> ",rcpt,StringComparison.OrdinalIgnoreCase);
                var parameters=rcpt.Split(' ',StringSplitOptions.RemoveEmptyEntries);
                var notify=Assert.Single(parameters,x=>x.StartsWith("NOTIFY=",StringComparison.OrdinalIgnoreCase));
                Assert.Equal(new[]{"DELAY","FAILURE"},notify[7..].Split(',').OrderBy(x=>x,StringComparer.Ordinal).ToArray());
            }
            else Assert.Equal("RCPT TO:<"+recipient+">",rcpt);
            await Reply(secureWriter,"250 OK",ct);
        }
        Assert.Equal("DATA",await secureReader.ReadLineAsync(ct),ignoreCase:true);
        await Reply(secureWriter,"354 End data with <CRLF>.<CRLF>",ct);
        using var data=new MemoryStream();
        while(true)
        {
            var line=await secureReader.ReadLineAsync(ct);
            Assert.NotNull(line);
            if(line==".") break;
            // Undo SMTP transparency dot-stuffing; capture actual MIME after DATA framing.
            if(line.StartsWith("..",StringComparison.Ordinal)) line=line[1..];
            var bytes=Encoding.ASCII.GetBytes(line+"\r\n");
            await data.WriteAsync(bytes,ct);
            Assert.InRange(data.Length,0L,OutboundEmail.MaximumMimeBytes);
        }
        await Reply(secureWriter,"250 Accepted",ct);
        Assert.Equal("QUIT",await secureReader.ReadLineAsync(ct),ignoreCase:true);
        await Reply(secureWriter,"221 Goodbye",ct);
        return data.ToArray();
    }

    private static StreamWriter Writer(Stream stream) => new(stream,Encoding.ASCII,leaveOpen:true)
        {NewLine="\r\n",AutoFlush=true};
    private static Task Reply(StreamWriter writer,string value,CancellationToken ct) =>
        writer.WriteLineAsync(value.AsMemory(),ct);
}
