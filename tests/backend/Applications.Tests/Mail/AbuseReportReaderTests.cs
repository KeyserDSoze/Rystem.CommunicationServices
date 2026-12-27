using System.Text;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Mail.Submission;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>What is read from a complaint report, before anybody is believed (002-FR-052).</summary>
public sealed class AbuseReportReaderTests
{
    private const string To = "fbl@mx.platform.test", Path = "b+0123456789abcdef0123456789abcdef@bounce.mail.test";
    private static readonly Guid Message = Guid.Parse("11112222-3333-4444-5555-666677778888");
    private static readonly string Id = $"{Message:N}@mail.test";

    private static Task<AbuseReport?> ReadAsync(byte[] message) =>
        new MimeKitAbuseReportReader().ReadAsync(new MemoryStream(message), CancellationToken.None);

    private static string Text(AbuseReport? report) => report is null ? "none" : string.Join(" | ",
        string.Join(",", report.Recipients), string.Join(",", report.ReturnPaths), report.MessageId, report.FromDomain);

    [Fact]
    public async Task A_report_names_the_recipient_and_shows_the_header_of_the_message()
    {
        var report = SyntheticArf.Named(To, SyntheticArf.Original(Message, Path), "First@EXAMPLE.org", Path);
        Assert.Equal($"first@example.org | {Path} | {Id} | mail.test", Text(await ReadAsync(report)));
    }

    [Theory]
    [InlineData("message/rfc822")]
    [InlineData("text/rfc822-headers")]
    [InlineData("message/rfc822-headers")]
    public async Task The_header_is_read_in_every_form_providers_use(string type) =>
        Assert.Equal($" | {Path} | {Id} | mail.test",
            Text(await ReadAsync(SyntheticArf.Report(To, SyntheticArf.Original(Message, Path), originalType: type))));

    [Fact]
    public async Task A_redacted_report_still_tells_which_message() => Assert.Equal($" |  | {Id} | ",
        Text(await ReadAsync(SyntheticArf.Redacted(To, Message))));

    [Fact]
    public async Task Every_recipient_named_is_read_once_and_only_so_many()
    {
        var fields = string.Join("\n", Enumerable.Range(0, 40).Select(i => $"Original-Rcpt-To: <r{i / 2}@example.org>"));
        var report = await ReadAsync(SyntheticArf.Report(To, SyntheticArf.Original(Message), fields));
        Assert.Equal(Enumerable.Range(0, 20).Select(i => $"r{i}@example.org"), report!.Recipients);
        Assert.Empty((await ReadAsync(SyntheticArf.Report(To, SyntheticArf.Original(Message),
            "Original-Rcpt-To: nobody\nOriginal-Rcpt-To: <a b@example.org>")))!.Recipients);
    }

    [Theory]
    [InlineData("abuse", true)]
    [InlineData("Abuse", true)]
    [InlineData("fraud", true)]
    [InlineData("not-spam", false)]
    [InlineData("auth-failure", false)]
    [InlineData("virus", false)]
    [InlineData("other", false)]
    [InlineData("", false)]
    public async Task Only_a_report_of_abuse_is_a_complaint(string type, bool complaint) => Assert.Equal(complaint,
        await ReadAsync(SyntheticArf.Report(To, SyntheticArf.Original(Message), type: type)) is not null);

    [Fact]
    public async Task Two_message_ids_or_authors_identify_nothing()
    {
        var original = SyntheticArf.Original(Message) + $"\nMessage-ID: <{Guid.NewGuid():N}@mail.test>\nFrom: x@other.test";
        Assert.Equal(" |  |  | ", Text(await ReadAsync(SyntheticArf.Report(To, original))));
        // Not one of the platform's: nothing to look up, and the author still says which domain sent it.
        Assert.Equal(" |  |  | mail.test", Text(await ReadAsync(SyntheticArf.Report(To,
            SyntheticArf.Original(Message, messageId: "<abc.def@mail.test>")))));
    }

    [Theory]
    // Shown: a domain to compare.
    [InlineData("From: Sender <sender@mail.test>", "mail.test", false)]
    // Hidden or left out by the provider.
    [InlineData("From: <X>", null, false)]
    [InlineData("From: redacted", null, false)]
    [InlineData("From: xxxx@xxxx", null, false)]
    [InlineData("X-Original-From: a@mail.test", null, false)]
    // Present and impossible to tell.
    [InlineData("From: a@mail.test, b@other.test", null, true)]
    [InlineData("From: a@mail.test\nFrom: b@other.test", null, true)]
    [InlineData("From: Team: a@mail.test;", null, true)]
    [InlineData("From: a@mail.test <b@other.test> c@third.test", null, true)]
    [InlineData("From: a@[192.0.2.1]", null, true)]
    public async Task A_hidden_author_is_told_apart_from_an_ambiguous_one(string from, string? domain, bool ambiguous)
    {
        var report = await ReadAsync(SyntheticArf.Report(To,
            SyntheticArf.Original(Message).Replace("From: Sender <sender@mail.test>", from, StringComparison.Ordinal)));
        Assert.Equal((domain, ambiguous), (report!.FromDomain, report.AmbiguousAuthor));
    }

    // What the platform sends for a submitted message is what a provider later quotes.
    [Theory]
    [InlineData("Message-ID: <{id}>")]
    [InlineData("message-id:<{id}>")]
    [InlineData("Message-ID:\r\n <{id}>")]
    [InlineData("Message-ID: (a) <{id}>")]
    [InlineData("Message-ID: =?us-ascii?q?<{id}>?=")]
    [InlineData("Message-ID: =?us-ascii?b?{base64}?=")]
    public async Task A_submitted_message_cannot_carry_an_identifier_of_another(string header)
    {
        header = header.Replace("{id}", Id, StringComparison.Ordinal).Replace("{base64}",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"<{Id}>")), StringComparison.Ordinal);
        var submitted = SubmissionHeaders.Prepare(Encoding.ASCII.GetBytes(
            $"From: sender@mail.test\r\nTo: first@example.org\r\n{header}\r\n\r\nHi\r\n"), "sender@mail.test",
            DateTimeOffset.UnixEpoch);
        var sent = Encoding.ASCII.GetString(submitted.Message!);

        var report = await ReadAsync(SyntheticArf.Report(To,
            sent[..sent.IndexOf("\r\n\r\n", StringComparison.Ordinal)].Replace("\r\n", "\n", StringComparison.Ordinal),
            originalType: "message/rfc822-headers"));
        Assert.Equal("mail.test", report!.FromDomain);
        Assert.NotEqual(Id, report.MessageId);
    }

    [Fact]
    public async Task Anything_else_is_not_a_complaint()
    {
        Assert.Null(await ReadAsync(SyntheticDsn.Postfix(To, SyntheticDsn.Group("first@example.org"))));
        Assert.Null(await ReadAsync(SyntheticDsn.AutoReply(To)));
        Assert.Null(await ReadAsync([]));
        Assert.Null(await ReadAsync(Encoding.ASCII.GetBytes("\0\0\0 not a message")));
        var report = Encoding.ASCII.GetString(SyntheticArf.Named(To, SyntheticArf.Original(Message)));
        Assert.Null(await ReadAsync(Encoding.ASCII.GetBytes(report.Replace("report-type=feedback-report",
            "report-type=other", StringComparison.Ordinal))));
        Assert.Null(await ReadAsync(Encoding.ASCII.GetBytes(report.Replace("message/feedback-report", "text/plain",
            StringComparison.Ordinal))));
        // Cut before the machine-readable part.
        Assert.Null(await ReadAsync(Encoding.ASCII.GetBytes(report[..report.IndexOf("Feedback-Type", StringComparison.Ordinal)])));
    }

    [Fact]
    public async Task Only_the_beginning_of_a_large_or_crafted_report_is_read()
    {
        var original = SyntheticArf.Original(Message) + "\n\n" + new string('x', 70) + "\n" +
            string.Concat(Enumerable.Repeat(new string('y', 76) + "\n", 30_000));
        Assert.Equal($" |  | {Id} | mail.test", Text(await ReadAsync(SyntheticArf.Report(To, original))));
        // The machine-readable part beyond what is read.
        var late = Encoding.ASCII.GetString(SyntheticArf.Named(To, SyntheticArf.Original(Message))).Replace(
            "This is an abuse report", string.Concat(Enumerable.Repeat(new string('z', 76) + "\r\n", 3_000)),
            StringComparison.Ordinal);
        Assert.Null(await ReadAsync(Encoding.ASCII.GetBytes(late)));
        var parts = "Content-Type: multipart/report; report-type=feedback-report; boundary=b\r\n\r\n" +
            string.Concat(Enumerable.Repeat("--b\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n", 20_000));
        Assert.Null(await ReadAsync(Encoding.ASCII.GetBytes(parts)));
    }
}
