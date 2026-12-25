using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Configuration;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Scanning;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class ClamdContentScannerTests
{
    private static CancellationToken Ct => CancellationToken.None;

    [Theory]
    [InlineData("stream: OK", ContentScanOutcome.Clean)]
    [InlineData("stream: Win.Test.EICAR_HDB-1 FOUND", ContentScanOutcome.Infected)]
    [InlineData("stream: Heuristics.Limits.Exceeded.MaxFileSize FOUND", ContentScanOutcome.Infected)]
    [InlineData("INSTREAM size limit exceeded. ERROR", ContentScanOutcome.Unavailable)]
    [InlineData("stream: OK FOUND ERROR", ContentScanOutcome.Unavailable)]
    [InlineData("garbage", ContentScanOutcome.Unavailable)]
    public async Task The_answer_of_clamd_decides(string answer, ContentScanOutcome expected)
    {
        await using var clamd = new FakeClamd(answer);
        var data = Enumerable.Range(0, 200_000).Select(x => (byte)x).ToArray();
        Assert.Equal(expected, await clamd.Scanner().ScanAsync(new MemoryStream(data), Ct));
        Assert.Equal("zINSTREAM", clamd.Command);
        Assert.Equal(data, clamd.Received);
    }

    [Fact]
    public async Task Oversized_reply_silence_or_no_server_are_unavailable()
    {
        await using (var clamd = new FakeClamd("stream: " + new string('x', 10_000) + " FOUND"))
            Assert.Equal(ContentScanOutcome.Unavailable, await clamd.Scanner().ScanAsync(new MemoryStream([1]), Ct));
        await using (var silent = new FakeClamd(null))
            Assert.Equal(ContentScanOutcome.Unavailable, await silent.Scanner(0.3).ScanAsync(new MemoryStream([1]), Ct));
        var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var closed = ((IPEndPoint)port.LocalEndpoint).Port;
        port.Stop();
        var none = new ClamdContentScanner(new DnsEndPoint("127.0.0.1", closed), TimeSpan.FromSeconds(2));
        Assert.Equal(ContentScanOutcome.Unavailable, await none.ScanAsync(new MemoryStream([1]), Ct));
        Assert.False(await none.PingAsync(Ct));
    }

    [Fact]
    public async Task A_cancelled_scan_is_cancelled_and_not_reported_as_unavailable()
    {
        await using var silent = new FakeClamd(null);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            silent.Scanner(30).ScanAsync(new MemoryStream([1]), cancel.Token));
    }

    [Fact]
    public async Task Ping_answers_pong()
    {
        await using var clamd = new FakeClamd("PONG");
        Assert.True(await clamd.Scanner().PingAsync(Ct));
        Assert.Equal("zPING", clamd.Command);
    }

    [Fact]
    public async Task Without_a_configured_scanner_everything_is_unavailable()
    {
        var scanner = ContentScannerConfiguration.Create(new ConfigurationBuilder().Build());
        Assert.Equal(ContentScanOutcome.Unavailable, await scanner.ScanAsync(new MemoryStream([1]), Ct));
        Assert.False(await scanner.PingAsync(Ct));
        var bad = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ContentScanner:Clamd:Host"] = "clamd", ["ContentScanner:Clamd:Port"] = "70000"
        }).Build();
        Assert.Throws<InvalidOperationException>(() => ContentScannerConfiguration.Create(bad));
    }
}
