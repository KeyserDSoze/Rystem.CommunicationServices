using System.Text;
using Rystem.CommunicationServices.Domains.Mail;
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
