// MailKit marks most of what a test reads as possibly null; a null would fail the assertion anyway.
#nullable disable warnings
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Crypto;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Rystem.CommunicationServices.MailHost.Delivery;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;
using static Rystem.CommunicationServices.MailHost.Tests.Submission.SubmissionWorld;

namespace Rystem.CommunicationServices.MailHost.Tests.Submission;

/// <summary>A mail program submits, a dispatcher sends what was stored, and a receiving server reads it
/// (009-AC-07, 008-AC-09..AC-11).</summary>
[Collection("DKIM signing")]
public sealed class SubmissionInteropTests : SubmissionHostFixture
{
    private static CancellationToken Ct => CancellationToken.None;

    private static MailKitEmailTransport Relay(FakeSmtpPeer peer) => new(
        new SmtpRelayOptions("localhost", peer.Port, SmtpRelayTls.StartTls, "relay-user", "synthetic-password"),
        new SafeSocketConnector(new FakeHostResolver()), peer.Trust);

    private static async Task DispatchAsync(SubmissionWorld world, FakeSmtpPeer peer) =>
        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await world.Lab.Dispatcher(Relay(peer)).RunOnceAsync(Ct));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_mail_program_sends_an_attachment_that_arrives_signed_and_unchanged(bool implicitTls)
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var peer = new FakeSmtpPeer();
        var attachment = RandomNumberGenerator.GetBytes(400_000);
        var builder = new BodyBuilder { TextBody = "See the file.\n.leading dot\n" };
        builder.Attachments.Add("data.bin", attachment, new ContentType("application", "octet-stream"));
        using var message = new MimeMessage { Subject = "Report", Body = builder.ToMessageBody() };
        message.From.Add(new MailboxAddress("Anna", Address));
        message.To.Add(new MailboxAddress("First", "first@example.org"));
        message.Cc.Add(new MailboxAddress("", "second@example.org"));
        message.Bcc.Add(new MailboxAddress("", "hidden@example.org"));
        using (var client = await world.ClientAsync(host, implicitTls))
        {
            await client.SendAsync(message);
            await client.DisconnectAsync(true);
        }

        await DispatchAsync(world, peer);

        var wire = Assert.Single(peer.Messages);
        using var received = MimeMessage.Load(new MemoryStream(wire));
        await VerifyDkimAsync(world.Lab, received);
        Assert.Equal("Report", received.Subject);
        Assert.Equal(Address, Assert.Single(received.From.Mailboxes).Address);
        Assert.DoesNotContain("hidden@example.org", Encoding.Latin1.GetString(wire));
        Assert.Equal(3, peer.Commands.Count(x => x.StartsWith("RCPT TO:", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains("See the file.\n.leading dot", received.TextBody.ReplaceLineEndings("\n"));
        using var content = new MemoryStream();
        await ((MimePart)Assert.Single(received.Attachments)).Content.DecodeToAsync(content);
        Assert.Equal(attachment, content.ToArray());
    }

    [Fact]
    public async Task What_is_sent_is_the_signature_the_allowed_header_and_the_body_as_it_was()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var peer = new FakeSmtpPeer();
        const string kept = "From: Anna <sender@mail.test>\r\nTo: first@example.org\r\nSubject: Raw\r\n" +
            "Date: Fri, 25 Dec 2026 10:00:00 +0000\r\nMessage-ID: <raw@mail.test>\r\nX-Kept:  two  spaces \r\n" +
            "MIME-Version: 1.0\r\nContent-Type: text/plain;\r\n\tcharset=us-ascii\r\n";
        const string removed = "Return-Path: <x@example.org>\r\nReceived: from laptop\r\n by nowhere\r\n" +
            "Authentication-Results: x; spf=pass\r\nDKIM-Signature: v=1; d=bank.test\r\nARC-Seal: i=1\r\n" +
            "Resent-From: ceo@mail.test\r\nBcc: hidden@example.org\r\nSender: sender@mail.test\r\n";
        var body = "..stuffed\r\n \r\ntrailing space \r\n" + new string('x', 997) + "\r\n\r\n";
        await using (var wire = await world.SignedInAsync(host))
            // On the wire a leading dot is doubled.
            Assert.StartsWith("250 ", await SubmissionWorld.SendAsync(wire,
                Encoding.ASCII.GetBytes(removed + kept + "\r\n" + body.Replace("..stuffed", "...stuffed")), Address,
                "first@example.org", "hidden@example.org"));

        await DispatchAsync(world, peer);

        var sent = Encoding.ASCII.GetString(Assert.Single(peer.Messages));
        Assert.StartsWith("DKIM-Signature: ", sent);
        Assert.EndsWith(kept + "\r\n" + body, sent);
        var signature = sent[..^(kept.Length + 2 + body.Length)];
        Assert.DoesNotContain(signature.Split("\r\n"), x => x.Length > 0 && x[0] is not (' ' or '\t') && !x.StartsWith("DKIM-Signature:"));
        using var received = MimeMessage.Load(new MemoryStream(peer.Messages[0]));
        await VerifyDkimAsync(world.Lab, received);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_eight_bit_message_is_never_re_encoded(bool accepts)
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var peer = new FakeSmtpPeer { OfferEightBit = accepts };
        var message = Encoding.UTF8.GetBytes("From: sender@mail.test\r\nTo: first@example.org\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: 8bit\r\n\r\nperch\u00e9\r\n");
        await using (var wire = await world.SignedInAsync(host))
            Assert.StartsWith("250 ", await SubmissionWorld.SendAsync(wire, message));
        var id = await world.Lab.Mail.ScalarAsync<Guid>("SELECT id FROM email_outbox");

        await world.Lab.Dispatcher(Relay(peer)).RunOnceAsync(Ct);

        if (accepts)
        {
            Assert.Contains("BODY=8BITMIME", Assert.Single(peer.Commands, x => x.StartsWith("MAIL ")));
            Assert.Contains("perch\u00c3\u00a9\r\n", Encoding.Latin1.GetString(Assert.Single(peer.Messages)));
        }
        else
        {
            Assert.Empty(peer.Messages);
            Assert.DoesNotContain(peer.Commands, x => x.StartsWith("MAIL "));
            Assert.Equal(("failed", 1, "encoding_unsupported"), await world.Lab.Delivery.UnitAsync(id));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Direct_delivery_sends_the_stored_message_only_as_it_is(bool eightBit)
    {
        await using var direct = await LabAsync();
        await using var world = await SubmissionWorld.CreateAsync(await SubmissionLabAsync(direct));
        await direct.Lab.ExecuteAsync("UPDATE email_direct_addresses SET local_address='127.0.0.1'");
        await using var host = world.Start();
        await using var peer = new FakeSmtpPeer();
        await using (var wire = await world.SignedInAsync(host))
            Assert.StartsWith("250 ", await SubmissionWorld.SendAsync(wire,
                SubmissionLab.Message(body: eightBit ? "Hello there, perch\u00e9.\r\n" : "Hello there.\r\n")));
        var dns = new FakeDns().Mx("example.org", 10, "localhost").A("localhost", "127.0.0.1");
        var transport = new DirectDeliveryTransport(dns,
            new(peer.Port, true, [], new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5))), peer.Trust);
        var dispatcher = new DeliveryService(direct.Host, new MimeKitEmailComposer(direct.Lab.Policy), direct.Lab.Signer,
            transport, direct.Lab.Policy, TimeProvider.System, direct.Lab.Credentials, new RelayDestinationRules(true, true),
            () => 0.5, direct.Host, new("node-1", [IPAddress.Loopback]), [TransportKind.Direct],
            new PostgresSubmittedContentReader(direct.Host, world.Lab.Mail.Content));

        var result = await dispatcher.RunOnceAsync(Ct);

        // The peer does not offer 8BITMIME.
        if (eightBit)
        {
            Assert.Equal(DispatchCycleResult.PermanentFailureRecorded, result);
            Assert.Empty(peer.Messages);
            Assert.DoesNotContain(peer.Commands, x => x.StartsWith("MAIL "));
            Assert.Equal("encoding_unsupported",
                await direct.Lab.ScalarAsync<string>("SELECT reason FROM email_outbox_deliveries"));
            return;
        }
        Assert.Equal(DispatchCycleResult.AcceptedRecorded, result);

        using var received = MimeMessage.Load(new MemoryStream(Assert.Single(peer.Messages)));
        await VerifyDkimAsync(world.Lab, received);
        Assert.Contains("Hello there.", received.TextBody);
    }

    [Fact]
    public async Task The_submission_and_delivery_hosts_carry_a_message_from_a_mail_program_to_the_relay()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var peer = new FakeSmtpPeer();
        var worker = await world.Lab.Delivery.RoleAsync(DeliveryLab.HostFunctions);
        await using var delivery = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            foreach (var (key, value) in new Dictionary<string, string?>
            {
                ["MailHost:Role"] = "delivery",
                ["EmailDelivery:Enabled"] = "true",
                ["EmailDelivery:NodeName"] = "node-1",
                ["EmailDelivery:Kinds"] = "platform_relay",
                ["EmailSmtp:Host"] = "localhost",
                ["EmailSmtp:Port"] = peer.Port.ToString(),
                ["EmailSmtp:Tls"] = "StartTls",
                ["EmailDkim:Enabled"] = "true",
                ["EmailDkim:WrappingKeyId"] = "synthetic",
                ["EmailDkim:WrappingKeyBase64"] = Convert.ToBase64String(world.Lab.Delivery.WrappingKey),
                ["ConnectionStrings:PostgresDelivery"] = worker,
                ["ConnectionStrings:PostgresDkimSigning"] = world.Lab.Delivery.SigningConnection,
                ["ContentStorage:Mode"] = "Local",
                ["ContentStorage:Local:Path"] = world.Lab.Mail.Folder,
                ["ContentStorage:Encryption:ActiveKeyId"] = "k1",
                ["ContentStorage:Encryption:Keys:k1"] = Convert.ToBase64String(world.Lab.Mail.Key)
            })
                builder.UseSetting(key, value);
            builder.ConfigureTestServices(services => services.AddSingleton(peer.Trust));
        });
        delivery.CreateClient().Dispose();
        using (var client = await world.ClientAsync(host, implicitTls: true))
        {
            using var message = MimeMessage.Load(new MemoryStream(SubmissionLab.Message()));
            await client.SendAsync(message);
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        while (await world.Lab.Mail.ScalarAsync<string>("SELECT state FROM email_outbox") != "sent")
            await Task.Delay(100, deadline.Token);

        Assert.Single(peer.Messages);
    }

    private static async Task VerifyDkimAsync(SubmissionLab lab, MimeMessage message)
    {
        var header = Assert.Single(message.Headers, x => x.Id == HeaderId.DkimSignature);
        Assert.Contains("d=mail.test", header.Value);
        var published = await lab.Mail.ScalarAsync<string>("SELECT public_key FROM email_dkim_keys");
        // The published p= value is a PKCS#1 key; MimeKit's locator reads SubjectPublicKeyInfo.
        using var rsa = RSA.Create();
        rsa.ImportRSAPublicKey(Convert.FromBase64String(published), out _);
        var verifier = new DkimVerifier(new Locator("v=DKIM1; k=rsa; p=" + Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo())));
        Assert.True(await verifier.VerifyAsync(message, header));
    }

    private sealed class Locator(string txt) : DkimPublicKeyLocatorBase
    {
        public override AsymmetricKeyParameter LocatePublicKey(string methods, string domain, string selector,
            CancellationToken cancellationToken = default) => GetPublicKey(txt);
        public override Task<AsymmetricKeyParameter> LocatePublicKeyAsync(string methods, string domain, string selector,
            CancellationToken cancellationToken = default) => Task.FromResult(GetPublicKey(txt));
    }
}
