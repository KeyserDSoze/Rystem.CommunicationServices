using System.Net;
using System.Security.Cryptography;
using System.Text;
using MimeKit;
using MimeKit.Cryptography;
using Rystem.CommunicationServices.Business.Mail.Inbound;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Mail.Auth;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Rystem.CommunicationServices.MailHost.Tests;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>SPF, DKIM and DMARC of a received message against a synthetic zone (004-AC-08, AC-09).</summary>
[Collection("DKIM signing")]
public sealed class SenderAuthenticationTests : IDisposable
{
    private static readonly IPAddress Client = IPAddress.Parse("203.0.113.7");
    private readonly RSA key = RSA.Create(2048);
    private readonly FakeDns dns = new FakeDns()
        .Txt("sender.test", "v=spf1 ip4:203.0.113.7 -all").Txt("_dmarc.sender.test", "v=DMARC1; p=reject")
        .Ptr("7.113.0.203.in-addr.arpa", "out.sender.test");

    public SenderAuthenticationTests() =>
        dns.Txt("s1._domainkey.sender.test", "v=DKIM1; k=rsa; p=" + Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));

    public void Dispose() => key.Dispose();

    private const string Headers = "From: Bob <bob@sender.test>\r\nTo: anna@mail.test\r\nSubject: Hello\r\n" +
        "Date: Fri, 25 Dec 2026 10:00:00 +0000\r\nMessage-ID: <1@sender.test>\r\n";
    private const string Plain = Headers + "\r\nPlain body.\r\n";

    private byte[] Signed(string message, string domain = "sender.test")
    {
        var signer = new DkimSigner(new MemoryStream(Encoding.ASCII.GetBytes(key.ExportPkcs8PrivateKeyPem())), domain, "s1")
        {
            SignatureAlgorithm = DkimSignatureAlgorithm.RsaSha256
        };
        using var parsed = MimeMessage.Load(new MemoryStream(Encoding.ASCII.GetBytes(message)));
        signer.Sign(parsed, [HeaderId.From, HeaderId.To, HeaderId.Subject]);
        var output = new MemoryStream();
        var options = FormatOptions.Default.Clone();
        options.NewLineFormat = NewLineFormat.Dos;
        parsed.WriteTo(options, output);
        return output.ToArray();
    }

    private Task<SenderVerdicts> VerifyAsync(byte[] message, string sender = "bob@sender.test", string greeting = "out.sender.test",
        IPAddress? client = null) => new MimeKitSenderAuthentication(dns, new DomainAdmissionPolicy(true))
        .VerifyAsync(new MemoryStream(message), client ?? Client, greeting, sender, CancellationToken.None);

    private Task<SenderVerdicts> VerifyAsync(string message, string sender = "bob@sender.test", IPAddress? client = null) =>
        VerifyAsync(Encoding.ASCII.GetBytes(message), sender, client: client);

    [Fact]
    public async Task An_authorized_and_signed_message_passes()
    {
        var verdicts = await VerifyAsync(Signed(Plain));
        Assert.Equal(("sender.test", "bob@sender.test", SpfVerdict.Pass, "sender.test"),
            (verdicts.FromDomain, verdicts.FromAddress, verdicts.Spf, verdicts.SpfDomain));
        Assert.Equal(["sender.test"], verdicts.DkimDomains);
        Assert.Equal((false, DmarcOutcome.Pass, DmarcPolicy.None, false, false, false),
            (verdicts.DkimFailed, verdicts.Dmarc, verdicts.Requested, verdicts.TemporaryError, verdicts.RiskyAttachment,
                verdicts.NoReverseDns));
    }

    [Fact]
    public async Task A_forged_message_fails_and_the_domain_asks_to_refuse_it()
    {
        var altered = Encoding.ASCII.GetString(Signed(Plain)).Replace("Plain body.", "Send money.", StringComparison.Ordinal);
        var verdicts = await VerifyAsync(altered, client: IPAddress.Parse("198.51.100.1"));
        Assert.Equal((SpfVerdict.Fail, true, DmarcOutcome.Fail, DmarcPolicy.Reject, false, true),
            (verdicts.Spf, verdicts.DkimFailed, verdicts.Dmarc, verdicts.Requested, verdicts.TemporaryError, verdicts.NoReverseDns));
        Assert.Empty(verdicts.DkimDomains);
    }

    [Fact]
    public async Task A_signature_that_covers_only_part_of_the_body_does_not_count()
    {
        // simple/simple with l=: valid for the first 13 octets, so anything may follow.
        const string signedPart = "Plain body.\r\n", appended = "Appended by someone else.\r\n";
        var hash = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(signedPart)));
        var field = "DKIM-Signature: v=1; a=rsa-sha256; c=simple/simple; d=sender.test; s=s1; h=from; l=13;\r\n" +
            $"\tbh={hash}; b=";
        var signature = Convert.ToBase64String(key.SignData(
            Encoding.ASCII.GetBytes("From: Bob <bob@sender.test>\r\n" + field), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        var verdicts = await VerifyAsync(field + signature + "\r\n" + Plain + appended, client: IPAddress.Parse("198.51.100.1"));
        Assert.Empty(verdicts.DkimDomains);
        Assert.Equal(DmarcOutcome.Fail, verdicts.Dmarc);
    }

    [Fact]
    public async Task A_subdomain_follows_the_policy_of_the_organization_and_forwarding_passes_by_signature()
    {
        dns.Txt("_dmarc.org.test", "v=DMARC1; p=reject; sp=quarantine");
        var unsigned = await VerifyAsync(Plain.Replace("bob@sender.test", "bob@news.org.test"), "x@sender.test");
        Assert.Equal(("news.org.test", DmarcOutcome.Fail, DmarcPolicy.Quarantine),
            (unsigned.FromDomain, unsigned.Dmarc, unsigned.Requested));
        // Another server relays the message: SPF no longer passes, the signature still does.
        var forwarded = await VerifyAsync(Signed(Plain), "bounce@forwarder.test", client: IPAddress.Parse("198.51.100.1"));
        Assert.Equal((SpfVerdict.None, DmarcOutcome.Pass), (forwarded.Spf, forwarded.Dmarc));
        var none = await VerifyAsync(Plain.Replace("bob@sender.test", "bob@quiet.test"));
        Assert.Equal((DmarcOutcome.None, DmarcPolicy.None), (none.Dmarc, none.Requested));
    }

    [Theory]
    [InlineData("From: a@sender.test\r\nFrom: b@sender.test\r\n")]
    [InlineData("From: a@sender.test, b@sender.test\r\n")]
    [InlineData("From: nobody\r\n")]
    [InlineData("From: group: a@sender.test;\r\n")]
    [InlineData("")]
    public async Task A_message_has_exactly_one_author(string from)
    {
        var verdicts = await VerifyAsync(from + "Subject: x\r\n\r\nbody\r\n");
        Assert.Null(verdicts.FromDomain);
        Assert.Equal(SpfVerdict.Pass, verdicts.Spf);
    }

    [Fact]
    public async Task The_null_sender_is_checked_by_the_name_the_client_gave()
    {
        dns.Txt("out.sender.test", "v=spf1 ip4:203.0.113.7 -all");
        var verdicts = await VerifyAsync(Encoding.ASCII.GetBytes(Plain), "");
        Assert.Equal((SpfVerdict.Pass, "out.sender.test"), (verdicts.Spf, verdicts.SpfDomain));
    }

    [Fact]
    public async Task Failing_dns_delays_only_when_it_could_change_a_refusal()
    {
        dns.Unavailable.Add(("_dmarc.sender.test", DnsRecordType.Txt));
        Assert.True((await VerifyAsync(Signed(Plain))).TemporaryError);
        dns.Unavailable.Clear();

        dns.Unavailable.Add(("s1._domainkey.sender.test", DnsRecordType.Txt));
        // SPF already passes and is aligned: the key would change nothing.
        Assert.False((await VerifyAsync(Signed(Plain))).TemporaryError);
        Assert.True((await VerifyAsync(Signed(Plain), client: IPAddress.Parse("198.51.100.1"))).TemporaryError);
    }

    [Theory]
    [InlineData("invoice.exe", true)]
    [InlineData("Photo.JPG.SCR", true)]
    [InlineData("script.js ", true)]
    [InlineData("report.pdf", false)]
    public async Task An_attachment_that_runs_is_noticed(string name, bool risky)
    {
        var message = Headers + "MIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=x\r\n\r\n--x\r\n" +
            "Content-Type: text/plain\r\n\r\nhi\r\n--x\r\nContent-Type: application/octet-stream\r\n" +
            $"Content-Disposition: attachment; filename=\"{name}\"\r\n\r\ndata\r\n--x--\r\n";
        Assert.Equal(risky, (await VerifyAsync(message)).RiskyAttachment);
    }
}
