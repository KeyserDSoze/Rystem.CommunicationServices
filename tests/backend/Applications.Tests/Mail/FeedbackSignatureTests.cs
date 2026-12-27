using System.Text;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Rystem.CommunicationServices.MailHost.Tests;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Only a report signed by a provider the operator named has any effect (002-FR-048).</summary>
public sealed class FeedbackSignatureTests : IDisposable
{
    private const string To = "fbl@mx.platform.test";
    private readonly FeedbackSigner yahoo = new();
    private readonly FeedbackSigner stranger = new("isp.test");
    private readonly FakeDns dns = new();
    private static readonly byte[] Report = SyntheticArf.Named(To, SyntheticArf.Original(Guid.NewGuid()));

    public FeedbackSignatureTests()
    {
        yahoo.Publish(dns);
        stranger.Publish(dns);
    }

    public void Dispose()
    {
        yahoo.Dispose();
        stranger.Dispose();
    }

    private async Task<string> VerifyAsync(byte[] message, params string[] allowed)
    {
        if (allowed.Length == 0) allowed = [SyntheticArf.Yahoo];
        var result = await new MimeKitFeedbackSignatures(dns, TimeProvider.System).VerifyAsync(new MemoryStream(message),
            allowed.Select(x => FeedbackProvider.Parse(x)!).ToArray(), CancellationToken.None);
        return $"{result.Status}:{result.Signer}:{string.Join(",", result.Claimed)}";
    }

    private static byte[] Edited(byte[] message, Func<string, string> edit) =>
        Encoding.ASCII.GetBytes(edit(Encoding.ASCII.GetString(message)));

    private const string Trusted = "Trusted:arf.mail.yahoo.com:arf.mail.yahoo.com",
        Refused = "Untrusted::arf.mail.yahoo.com";

    [Fact]
    public async Task A_report_signed_by_a_listed_provider_is_believed() =>
        Assert.Equal(Trusted, await VerifyAsync(yahoo.Sign(Report)));

    [Fact]
    public async Task An_unsigned_report_or_one_of_another_signer_is_not()
    {
        Assert.Equal("Untrusted::", await VerifyAsync(Report));
        Assert.Equal("Untrusted::isp.test", await VerifyAsync(stranger.Sign(Report)));
        // With nobody listed, nothing is believed and nothing is asked of the DNS.
        var result = await new MimeKitFeedbackSignatures(dns, TimeProvider.System).VerifyAsync(
            new MemoryStream(yahoo.Sign(Report)), [], CancellationToken.None);
        Assert.Equal((FeedbackSignature.Untrusted, null), (result.Status, result.Signer));
        // Signed by both: the listed one counts.
        Assert.Equal("Trusted:arf.mail.yahoo.com:arf.mail.yahoo.com,isp.test",
            await VerifyAsync(yahoo.Sign(stranger.Sign(Report))));
    }

    [Fact]
    public async Task A_name_of_a_provider_without_its_key_proves_nothing()
    {
        using var forger = new FeedbackSigner();
        Assert.Equal(Refused, await VerifyAsync(forger.Sign(Report)));
        Assert.Equal(Refused, await VerifyAsync(Edited(yahoo.Sign(Report),
            x => x.Replace("abuse report for a message", "abuse report for any message", StringComparison.Ordinal))));
        Assert.Equal(Refused, await VerifyAsync(Edited(yahoo.Sign(Report),
            x => x.Replace("Subject: complaint", "Subject: Complaint!", StringComparison.Ordinal))));
        using var unpublished = new FeedbackSigner(selector: "other");
        Assert.Equal(Refused, await VerifyAsync(unpublished.Sign(Report)));
    }

    [Theory]
    // What is signed must be what is read: the author and the shape of the report.
    [InlineData("from:to:subject:date:mime-version", "")]
    [InlineData("to:subject:date:mime-version:content-type", "")]
    // A length tag leaves the rest of the body unsigned.
    [InlineData("from:content-type", "l=10; ")]
    // Expired.
    [InlineData("from:content-type", "x=1000000000; ")]
    public async Task A_signature_that_covers_too_little_is_refused(string fields, string tags) =>
        Assert.Equal(Refused, await VerifyAsync(yahoo.Sign(Report, fields, tags)));

    [Fact]
    public async Task A_signature_that_has_not_expired_counts() =>
        Assert.Equal(Trusted, await VerifyAsync(yahoo.Sign(Report, "from:content-type", "x=99999999999; ")));

    [Theory]
    [InlineData("From: \"X\" <x@elsewhere.test>\r\n")]
    [InlineData("Content-Type: text/plain\r\n")]
    public async Task A_second_author_or_content_type_added_later_is_refused(string header)
    {
        // Added above the signature: an added field is not covered, and a reader could prefer it.
        Assert.Equal(Refused, await VerifyAsync(Edited(yahoo.Sign(Report), x => header + x)));
    }

    [Fact]
    public async Task A_provider_can_be_bound_to_the_address_its_reports_come_from()
    {
        using var microsoft = new FeedbackSigner("hotmail.com");
        microsoft.Publish(dns);
        var report = microsoft.Sign(SyntheticArf.Redacted(To, Guid.NewGuid()));
        Assert.Equal("Trusted:hotmail.com:hotmail.com",
            await VerifyAsync(report, "hotmail.com staff@hotmail.com"));
        // Anybody with a mailbox there gets the same signature.
        var user = microsoft.Sign(SyntheticArf.Redacted(To, Guid.NewGuid(), "someone@hotmail.com"));
        Assert.Equal("Untrusted::hotmail.com", await VerifyAsync(user, "hotmail.com staff@hotmail.com"));
    }

    [Fact]
    public async Task Without_an_answer_of_the_DNS_the_report_waits()
    {
        dns.Unavailable.Add(("fbl._domainkey." + SyntheticArf.Yahoo, DnsRecordType.Txt));
        Assert.Equal("Unavailable::arf.mail.yahoo.com", await VerifyAsync(yahoo.Sign(Report)));
    }

    [Fact]
    public async Task Oversized_and_crafted_reports_are_not_parsed()
    {
        var large = yahoo.Sign(Edited(Report, x => x.Replace("This is an abuse report for a message you sent.",
            string.Concat(Enumerable.Repeat(new string('x', 76) + "\r\n", 140_000)), StringComparison.Ordinal)));
        Assert.Equal("Untrusted::", await VerifyAsync(large));
        var parts = yahoo.Sign(Edited(Report, x => x.Replace("This is an abuse report for a message you sent.",
            string.Concat(Enumerable.Repeat("--arf-1\r\nContent-Type: text/plain\r\n\r\na\r\n", 5_000)),
            StringComparison.Ordinal)));
        Assert.Equal("Untrusted::", await VerifyAsync(parts));
        Assert.Equal("Untrusted::", await VerifyAsync(Encoding.ASCII.GetBytes("\0 not a message")));
    }
}
