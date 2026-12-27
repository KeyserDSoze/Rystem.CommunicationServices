using System.Text;
using Rystem.CommunicationServices.Domains.Mail.Submission;
using Xunit;

namespace Rystem.CommunicationServices.Domains.Tests.Mail;

public sealed class SubmissionHeadersTests
{
    private const string Sender = "anna@mail.test";
    private static readonly DateTimeOffset Now = new(2026, 12, 25, 10, 30, 5, TimeSpan.FromHours(1));
    private const string Minimal = "From: anna@mail.test\r\nTo: b@example.org\r\nDate: Fri, 25 Dec 2026 09:00:00 +0000\r\n"
        + "Message-ID: <own@client.test>\r\nMIME-Version: 1.0\r\n";

    private static SubmissionHeaderResult Prepare(string message, string sender = Sender) =>
        SubmissionHeaders.Prepare(Encoding.Latin1.GetBytes(message), sender, Now);

    private static string Text(SubmissionHeaderResult result)
    {
        Assert.Equal(SubmissionRefusal.None, result.Refusal);
        return Encoding.Latin1.GetString(result.Message!);
    }

    [Fact]
    public void A_complete_message_is_unchanged()
    {
        var message = Minimal + "Subject: hi\r\n\r\nBody \u00e9\r\n\r\n  trailing \t\r\n";
        Assert.Equal(message, Text(Prepare(message)));
    }

    [Theory]
    [InlineData("Bcc: hidden@example.org")]
    [InlineData("bCC: hidden@example.org,\r\n second@example.org")]
    [InlineData("Return-Path: <x@evil.test>")]
    [InlineData("Received: from evil by evil")]
    [InlineData("Authentication-Results: mail.test; dkim=pass")]
    [InlineData("DKIM-Signature: v=1; d=mail.test;\r\n\tb=forged")]
    [InlineData("ARC-Seal: i=1")]
    [InlineData("ARC-Message-Signature: i=1")]
    [InlineData("Resent-From: x@evil.test")]
    [InlineData("Resent-Bcc: hidden@example.org")]
    [InlineData("Content-Length: 1")]
    public void Headers_a_client_may_not_set_are_removed_wherever_they_are(string header)
    {
        const string body = "\r\nBcc: this is body text\r\n";
        foreach (var message in new[] { header + "\r\n" + Minimal + body, Minimal + header + "\r\n" + body })
            Assert.Equal(Minimal + body, Text(Prepare(message)));
    }

    // The relay reads these as orders: further recipients, past suppression and limits, or other settings of its own.
    [Theory]
    [InlineData("X-SMTPAPI: {\"to\":[\"extra@example.org\"]}")]
    [InlineData("x-smtpapi: {\"filters\":{}}")]
    [InlineData("X-SG-EID: forged")]
    [InlineData("X-MC-BccAddress: extra@example.org")]
    [InlineData("x-mc-preserverecipients: true")]
    [InlineData("X-Mandrill-User: other")]
    [InlineData("X-SES-CONFIGURATION-SET: other")]
    [InlineData("X-SES-SOURCE-ARN: arn:aws:ses:::identity/other")]
    [InlineData("X-Mailgun-Recipient-Variables: {\"extra@example.org\":{}}")]
    [InlineData("X-PM-Message-Stream: broadcast")]
    [InlineData("X-MSYS-API: {\"options\":{}}")]
    [InlineData("X-Sib-Sandbox: drop")]
    [InlineData("X-Mailin-custom: a|b")]
    [InlineData("X-Brevo-Tag: other")]
    [InlineData("X-MJ-TemplateID: 1")]
    [InlineData("X-Mailjet-TrackOpen: 0")]
    [InlineData("X-Smtp2go-Template: 1")]
    [InlineData("X-ElasticEmail-Channel: other")]
    [InlineData("X-Postal-Tag: other")]
    [InlineData("X-MT-Category: other")]
    [InlineData("X-MailerSend-Tags: other")]
    [InlineData("X-SocketLabs-Deployment: other")]
    [InlineData("X-xsMailingId: 1")]
    [InlineData("X-SMTPCOM-Tracking: off")]
    [InlineData("X-Virtual-MTA: pool-a")]
    [InlineData("X-PMTA-Job: 1")]
    [InlineData("X-Kumo-Routing-Domain: evil.test")]
    [InlineData("X-APIHEADER: {}")]
    [InlineData("Resend-Idempotency-Key: 1")]
    [InlineData("X-SMTPAPI: {\"to\":\r\n [\"extra@example.org\"]}")]
    public void Headers_that_give_orders_to_a_relay_are_removed(string header)
    {
        const string body = "\r\nX-SMTPAPI: this is body text\r\n";
        foreach (var message in new[] { header + "\r\n" + Minimal + body, Minimal + header + "\r\n" + body })
            Assert.Equal(Minimal + body, Text(Prepare(message)));
    }

    [Theory]
    [InlineData("X-Mailer: Thunderbird")]
    [InlineData("X-Priority: 1")]
    [InlineData("X-MSMail-Priority: High")]
    [InlineData("X-MimeOLE: Produced By Microsoft")]
    [InlineData("X-Auto-Response-Suppress: All")]
    [InlineData("X-Entity-Ref-ID: 7")]
    [InlineData("X-Mailing-Reference: 7")]
    [InlineData("X-Mc: short")]
    [InlineData("X-PMS: other")]
    [InlineData("List-Unsubscribe: <mailto:leave@mail.test>")]
    public void Ordinary_extension_headers_are_kept(string header)
    {
        var message = Minimal + header + "\r\n\r\nx\r\n";
        Assert.Equal(message, Text(Prepare(message)));
    }

    [Fact]
    public void Date_message_id_and_MIME_version_are_added_when_absent()
    {
        var text = Text(Prepare("From: anna@mail.test\r\nTo: b@example.org\r\n\r\nx\r\n"));
        var lines = text.Split("\r\n");
        Assert.Equal("From: anna@mail.test", lines[0]);
        Assert.Equal("Date: Fri, 25 Dec 2026 09:30:05 +0000", lines[2]);
        Assert.Matches("^Message-ID: <[0-9a-f]{32}@mail\\.test>$", lines[3]);
        // Without it the MIME library adds one while signing, and what leaves would not be what was stored.
        Assert.Equal("MIME-Version: 1.0", lines[4]);
        Assert.EndsWith("\r\n\r\nx\r\n", text);
    }

    [Theory]
    [InlineData("From: anna@mail.test")]
    [InlineData("From: <anna@mail.test>")]
    [InlineData("From: Anna <anna@mail.test>")]
    [InlineData("From: \"Rossi, Anna <ceo@bank.test>\" <anna@mail.test>")]
    [InlineData("From: \"Anna \\\" R\" <anna@mail.test>")]
    [InlineData("From: =?utf-8?b?QW5uYQ==?= <anna@mail.test>")]
    [InlineData("From: A. Rossi\r\n <anna@mail.test>")]
    [InlineData("From: ANNA@Mail.Test")]
    [InlineData("from: anna@mail.test")]
    public void The_author_is_the_envelope_sender(string from)
    {
        var message = from + "\r\nDate: x\r\nMessage-ID: <a@b>\r\nMIME-Version: 1.0\r\n\r\nx\r\n";
        Assert.Equal(message, Text(Prepare(message)));
    }

    [Theory]
    [InlineData("To: b@example.org")]
    [InlineData("From: other@mail.test")]
    [InlineData("From: anna@other.test")]
    [InlineData("From:")]
    [InlineData("From: anna@mail.test, other@mail.test")]
    [InlineData("From: anna@mail.test\r\nFrom: anna@mail.test")]
    [InlineData("From: anna@mail.test\r\nfrom: ceo@bank.test")]
    [InlineData("From: group: anna@mail.test;")]
    [InlineData("From: anna@mail.test <ceo@bank.test>")]
    [InlineData("From: ceo@bank.test <anna@mail.test>")]
    [InlineData("From: <ceo@bank.test> <anna@mail.test>")]
    [InlineData("From: anna@mail.test (ceo@bank.test)")]
    [InlineData("From: (x) <anna@mail.test>")]
    [InlineData("From: <@relay.test:anna@mail.test>")]
    [InlineData("From: \"unterminated <anna@mail.test>")]
    [InlineData("From: \"a\"b\" <anna@mail.test>")]
    [InlineData("From: \"anna\"@mail.test")]
    [InlineData("From: Anna <anna@mail.test> trailing")]
    [InlineData("From: a, b <anna@mail.test>")]
    public void Anything_but_one_plain_author_equal_to_the_sender_is_refused(string headers)
    {
        var result = Prepare(headers + "\r\n\r\nx\r\n");
        Assert.Equal(SubmissionRefusal.Author, result.Refusal);
        Assert.Null(result.Message);
    }

    [Fact]
    public void A_sender_header_equal_to_the_author_is_removed_and_another_one_refused()
    {
        Assert.Equal(Minimal + "\r\nx\r\n", Text(Prepare(Minimal + "Sender: Anna <anna@mail.test>\r\n\r\nx\r\n")));
        Assert.Equal(SubmissionRefusal.Author, Prepare(Minimal + "Sender: other@mail.test\r\n\r\nx\r\n").Refusal);
        Assert.Equal(SubmissionRefusal.Author,
            Prepare(Minimal + "Sender: anna@mail.test\r\nSender: anna@mail.test\r\n\r\nx\r\n").Refusal);
    }

    [Theory]
    [InlineData("Subject : spaced name")]
    [InlineData("Bcc : hidden@example.org")]
    [InlineData("no colon here")]
    [InlineData(": empty name")]
    [InlineData("Bad Name: x")]
    [InlineData("X: a\rBcc: hidden@example.org")]
    [InlineData("X: a\nBcc: hidden@example.org")]
    [InlineData("X: a\0b")]
    [InlineData("X: a\u000bb")]
    [InlineData("Subject: one\r\nSubject: two")]
    [InlineData("Content-Type: text/plain\r\nContent-Type: text/html")]
    [InlineData("To: c@example.org")]
    [InlineData("Message-ID: <second@client.test>")]
    public void Malformed_or_ambiguous_headers_are_refused(string header) =>
        Assert.Equal(SubmissionRefusal.Malformed, Prepare(Minimal + header + "\r\n\r\nx\r\n").Refusal);

    [Fact]
    public void A_folded_line_cannot_start_the_header() =>
        Assert.Equal(SubmissionRefusal.Malformed, Prepare(" folded\r\n" + Minimal + "\r\nx\r\n").Refusal);

    [Fact]
    public void Header_text_is_ascii() =>
        Assert.Equal(SubmissionRefusal.NotAscii, Prepare(Minimal + "Subject: caff\u00e8\r\n\r\nx\r\n").Refusal);

    [Fact]
    public void Header_size_count_and_line_length_are_bounded()
    {
        var fields = string.Concat(Enumerable.Range(0, SubmissionHeaders.MaximumFields - 5).Select(x => $"X-{x}: y\r\n"));
        Assert.Equal(SubmissionRefusal.None, Prepare(Minimal + fields + "\r\nx\r\n").Refusal);
        Assert.Equal(SubmissionRefusal.HeaderTooLarge, Prepare(Minimal + fields + "X-Last: y\r\n\r\nx\r\n").Refusal);
        var large = string.Concat(Enumerable.Repeat("X: " + new string('a', 990) + "\r\n", 70));
        Assert.Equal(SubmissionRefusal.HeaderTooLarge, Prepare(Minimal + large + "\r\nx\r\n").Refusal);
        // Removed headers do not count against the fields that stay, but their bytes are bounded too.
        var received = string.Concat(Enumerable.Repeat("Received: " + new string('a', 980) + "\r\n", 70));
        Assert.Equal(SubmissionRefusal.HeaderTooLarge, Prepare(received + Minimal + "\r\nx\r\n").Refusal);
        Assert.Equal(SubmissionRefusal.Malformed, Prepare(Minimal + "X: " + new string('a', 996) + "\r\n\r\nx\r\n").Refusal);
    }

    [Fact]
    public void A_message_without_body_gets_an_empty_line_as_body()
    {
        Assert.Equal(Minimal + "\r\n\r\n", Text(Prepare(Minimal + "\r\n")));
        Assert.Equal(Minimal + "\r\n\r\n", Text(Prepare(Minimal)));
    }

    [Fact]
    public void A_message_without_header_has_no_author() =>
        Assert.Equal(SubmissionRefusal.Author, Prepare("\r\nFrom: anna@mail.test\r\n").Refusal);

    [Fact]
    public void Body_bytes_are_never_changed()
    {
        var body = new byte[300_000];
        new Random(7).NextBytes(body);
        var message = Encoding.ASCII.GetBytes(Minimal + "Bcc: h@example.org\r\n\r\n").Concat(body).ToArray();
        var result = SubmissionHeaders.Prepare(message, Sender, Now);
        Assert.Equal(Encoding.ASCII.GetBytes(Minimal + "\r\n").Concat(body).ToArray(), result.Message);
    }

    // Complaints are correlated by the identifier the platform writes (002-FR-052): no client may bring one.
    [Theory]
    [InlineData("<0123456789abcdef0123456789abcdef@other.test>")]
    [InlineData("<0123456789ABCDEF0123456789ABCDEF@mail.test>")]
    [InlineData("0123456789abcdef0123456789abcdef@mail.test")]
    [InlineData("\r\n <0123456789abcdef0123456789abcdef@mail.test>")]
    [InlineData("<0123456789abcdef\r\n 0123456789abcdef@mail.test>")]
    [InlineData("(mine) <0123456789abcdef0123456789abcdef@mail.test>")]
    [InlineData("=?us-ascii?q?<0123456789abcdef0123456789abcdef@mail.test>?=")]
    public void An_identifier_of_the_platforms_form_is_replaced(string identifier)
    {
        var text = Text(Prepare(Minimal.Replace("<own@client.test>", identifier, StringComparison.Ordinal) + "\r\nHi\r\n"));
        Assert.DoesNotContain("=?", text);
        Assert.DoesNotContain("0123456789abcdef", text, StringComparison.OrdinalIgnoreCase);
        Assert.Matches("\r\nMessage-ID: <[0-9a-f]{32}@mail\\.test>\r\n", text);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, "(?i)message-id:"));
    }

    [Theory]
    [InlineData("<CAF=abc+def.0123456789abcdef@mail.gmail.test>")]
    [InlineData("<8a1b2c3d-4e5f-6071-8293-a4b5c6d7e8f9@client.test>")]
    [InlineData("<0123456789abcdef0123456789abcde@client.test>")]
    public void Any_other_identifier_is_the_clients(string identifier) => Assert.Contains(
        "Message-ID: " + identifier + "\r\n",
        Text(Prepare(Minimal.Replace("<own@client.test>", identifier, StringComparison.Ordinal) + "\r\nHi\r\n")));

    [Fact]
    public void Replacing_an_identifier_does_not_let_a_second_one_through() => Assert.Equal(SubmissionRefusal.Malformed,
        Prepare(Minimal.Replace("<own@client.test>", "<0123456789abcdef0123456789abcdef@mail.test>",
            StringComparison.Ordinal) + "Message-ID: <own@client.test>\r\n\r\nHi\r\n").Refusal);

}
