using System.Text;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class MimeBoundsTests
{
    private static bool Fits(string message) => MimeBounds.Fits(new MemoryStream(Encoding.ASCII.GetBytes(message)));

    private static string Multipart(string boundary, IEnumerable<string> parts, string type = "mixed") =>
        $"Content-Type: multipart/{type}; boundary=\"{boundary}\"\r\n\r\n" +
        string.Concat(parts.Select(x => $"--{boundary}\r\n{x}\r\n")) + $"--{boundary}--\r\n";

    private static string Fields(int count) => string.Concat(Enumerable.Range(0, count).Select(i => $"X-{i}: v\r\n"));

    [Fact]
    public void Ordinary_messages_fit()
    {
        Assert.True(Fits("Subject: hi\r\n\r\nbody\r\n"));
        Assert.True(Fits(Multipart("b", Enumerable.Repeat("Content-Type: text/plain\r\n\r\ntext", 100))));
        // Long bodies with lines that look like headers or signatures are not headers.
        Assert.True(Fits("Subject: log\r\n\r\n" + string.Concat(Enumerable.Repeat("key: value\r\n--\r\n  indented\r\n", 30_000))));
    }

    [Fact]
    public void Too_many_parts_or_boundaries_do_not_fit()
    {
        Assert.False(Fits(Multipart("b", Enumerable.Repeat("Content-Type: text/plain\r\n\r\nx", 2001))));
        Assert.False(Fits(string.Concat(Enumerable.Range(0, 101).Select(i => $"Content-Type: multipart/mixed; boundary=b{i}\r\n")) + "\r\n"));
    }

    [Fact]
    public void Huge_part_headers_do_not_fit()
    {
        Assert.False(Fits(Multipart("b", [Fields(1001) + "\r\nx"])));
        Assert.False(Fits(Multipart("b", ["Subject: " + new string('a', 300_000) + "\r\n\r\nx"])));
        Assert.False(Fits(Multipart("b", ["Content-Type: text/plain\r\n" + string.Concat(Enumerable.Repeat(" a\r\n", 1001)) + "\r\nx"])));
        // The same inside an attached message, which starts its own header.
        Assert.False(Fits(Multipart("b", ["Content-Type:\r\n message/rfc822\r\n\r\n" + Fields(1001) + "\r\nx"])));
        Assert.False(Fits(Multipart("b", ["\r\n" + Fields(1001) + "\r\nx"], "digest")));
        // Many parts with moderately large headers add up.
        Assert.False(Fits(Multipart("b", Enumerable.Repeat(Fields(900) + "\r\nx", 30))));
    }

    [Fact]
    public void Boundary_forms_that_cannot_be_followed_do_not_fit()
    {
        Assert.False(Fits("Content-Type: multipart/mixed; boundary*0=a; boundary*1=b\r\n\r\nx\r\n"));
        Assert.False(Fits("Content-Type: multipart/mixed; boundary=\"a\\\"b\"\r\n\r\nx\r\n"));
    }
}
