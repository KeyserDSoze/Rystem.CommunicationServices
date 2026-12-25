using System.Diagnostics;
using System.Text;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Reports come from anyone: what reading one may cost is bounded, whatever its ten mebibytes hold.</summary>
public sealed class DeliveryReportReaderTests
{
    private const string To = "b+0123456789abcdef0123456789abcdef@bounce.mail.test";
    private const int TenMebibytes = 10 * 1024 * 1024;

    private static async Task<IReadOnlyList<DsnRecipient>?> ReadAsync(byte[] message) =>
        await new InternetDeliveryReportReader().ReadAsync(new MemoryStream(message), CancellationToken.None);

    private static byte[] Report(string after) => SyntheticDsn.Bytes($"""
        To: {To}
        MIME-Version: 1.0
        Content-Type: multipart/report; report-type=delivery-status; boundary="b"

        --b
        Content-Type: message/delivery-status

        Reporting-MTA: dns; mx.example.org

        Final-Recipient: rfc822; first@example.org
        Action: failed
        Status: 5.1.1


        """).Concat(Encoding.ASCII.GetBytes(after)).ToArray();

    private static string Repeat(string text, int bytes) => new StringBuilder().Insert(0, text, bytes / text.Length).ToString();

    [Fact]
    public async Task A_large_returned_message_does_not_hide_the_status_before_it()
    {
        var recipients = await ReadAsync(Report("--b\r\nContent-Type: message/rfc822\r\n\r\nSubject: x\r\n\r\n" +
            Repeat("returned line\r\n", TenMebibytes - 2000) + "--b--\r\n"));
        Assert.Equal("first@example.org", Assert.Single(recipients!).Address);
    }

    [Theory]
    [InlineData("folded")]
    [InlineData("headers")]
    [InlineData("parts")]
    public async Task A_hostile_report_costs_little(string shape)
    {
        var rest = shape switch
        {
            // One header folded over megabytes is read in quadratic time by a general parser.
            "folded" => "--b\r\nX: a\r\n" + Repeat(" b\r\n", 4 * 1024 * 1024),
            "headers" => "--b\r\n" + Repeat("a:\r\n", TenMebibytes - 1000),
            _ => Repeat("--b\r\n\r\n", TenMebibytes - 1000)
        };
        var message = Report(rest);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var clock = Stopwatch.StartNew();

        await ReadAsync(message);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"{shape}: {clock.Elapsed}");
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 300_000_000,
            $"{shape}: {(GC.GetAllocatedBytesForCurrentThread() - before) / 1_000_000} MB");
    }

    [Fact]
    public async Task A_status_that_does_not_fit_in_what_is_read_is_not_half_believed()
    {
        var human = SyntheticDsn.Bytes($"""
            To: {To}
            Content-Type: multipart/report; report-type=delivery-status; boundary="b"

            --b
            Content-Type: text/plain


            """);
        var message = human.Concat(Encoding.ASCII.GetBytes(Repeat("explanation\r\n", 128 * 1024 - human.Length - 150) +
            "--b\r\nContent-Type: message/delivery-status\r\n\r\nReporting-MTA: dns; x.test\r\n\r\n" +
            "Final-Recipient: rfc822; first@example.org\r\nAction: failed\r\nStatus: 5.1.1\r\n\r\n" +
            Repeat("X-Padding: y\r\n", 4000) + "--b--\r\n")).ToArray();
        Assert.Null(await ReadAsync(message));
    }
}
