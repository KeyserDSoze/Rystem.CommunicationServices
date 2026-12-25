using System.Text;
using Rystem.CommunicationServices.Domains.Mail.Imap;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class ImapMimeLayoutTests
{
    private const string Mixed =
        "From: a@x.test\r\nSubject: s\r\nContent-Type: multipart/mixed; boundary=\"B1\"\r\n\r\n" +
        "preamble\r\n" +
        "--B1\r\nContent-Type: multipart/alternative; boundary=B2\r\n\r\n" +
        "--B2\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nline one\r\nline two\r\n" +
        "--B2\r\nContent-Type: text/html\r\nContent-Transfer-Encoding: quoted-printable\r\n\r\n<p>x</p>\r\n" +
        "--B2--\r\n" +
        "--B1\r\nContent-Type: application/pdf; name=\"a \\\"b\\\".pdf\"\r\nContent-Disposition: attachment; filename=a.pdf; size=4\r\n" +
        "Content-ID: <id@x>\r\nContent-Description: The file\r\nContent-Transfer-Encoding: base64\r\n\r\nQUJD\r\n" +
        "--B1\r\nContent-Type: message/rfc822\r\n\r\n" +
        "Subject: inner\r\nContent-Type: multipart/mixed; boundary=B3\r\n\r\n--B3\r\n\r\ninner text\r\n--B3--\r\n" +
        "--B1--\r\nepilogue\r\n";

    private static async Task<(MimePartLayout Root, byte[] Bytes)> ReadAsync(string text, int chunk = 4096)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return (await MimeLayout.ReadAsync(new Trickle(bytes, chunk), CancellationToken.None), bytes);
    }

    private static string Body(byte[] bytes, MimePartLayout? part) =>
        part is null ? "<none>" : Encoding.UTF8.GetString(bytes[(int)part.BodyStart..(int)part.BodyEnd]);

    private static string Head(byte[] bytes, MimePartLayout part) =>
        Encoding.UTF8.GetString(bytes[(int)part.HeaderStart..(int)part.BodyStart]);

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(65536)]
    public async Task Parts_are_numbered_and_located_as_RFC_3501_says(int chunk)
    {
        var (root, bytes) = await ReadAsync(Mixed, chunk);

        Assert.Equal(("multipart", "mixed", 3), (root.Type, root.Subtype, root.Parts.Count));
        Assert.Equal(bytes.Length, root.BodyEnd);
        Assert.EndsWith("boundary=\"B1\"\r\n\r\n", Head(bytes, root));
        Assert.Equal("line one\r\nline two", Body(bytes, root.Find([1, 1])));
        Assert.Equal(2, root.Find([1, 1])!.Lines);
        Assert.Equal("Content-Type: text/plain; charset=utf-8\r\n\r\n", Head(bytes, root.Find([1, 1])!));
        Assert.Equal([("charset", "utf-8")], root.Find([1, 1])!.Parameters);
        Assert.Equal("<p>x</p>", Body(bytes, root.Find([1, 2])));
        Assert.Equal("quoted-printable", root.Find([1, 2])!.Encoding);
        Assert.StartsWith("--B2\r\n", Body(bytes, root.Find([1])));
        Assert.EndsWith("--B2--", Body(bytes, root.Find([1])));

        var pdf = root.Find([2])!;
        Assert.Equal(("application", "pdf", "QUJD", "<id@x>", "The file", "base64", "attachment"),
            (pdf.Type, pdf.Subtype, Body(bytes, pdf), pdf.Id, pdf.Description, pdf.Encoding, pdf.Disposition));
        Assert.Equal([("name", "a \"b\".pdf")], pdf.Parameters);
        Assert.Equal([("filename", "a.pdf"), ("size", "4")], pdf.DispositionParameters);

        var attached = root.Find([3])!;
        Assert.Equal(("message", "rfc822"), (attached.Type, attached.Subtype));
        Assert.StartsWith("Subject: inner\r\n", Body(bytes, attached));
        Assert.EndsWith("--B3--", Body(bytes, attached));
        Assert.Equal("Subject: inner\r\nContent-Type: multipart/mixed; boundary=B3\r\n\r\n", Head(bytes, attached.Message!));
        Assert.Equal("inner text", Body(bytes, root.Find([3, 1])));
        Assert.Null(root.Find([4]));
        Assert.Null(root.Find([2, 1]));
        Assert.Null(root.Find([1, 3]));
        Assert.Null(root.Find([3, 2]));
    }

    [Fact]
    public async Task A_simple_message_is_its_own_part_1()
    {
        var (root, bytes) = await ReadAsync("Subject: s\r\n\r\nbody\r\nmore\r\n");
        Assert.Equal(("text", "plain", 2L), (root.Type, root.Subtype, root.Lines));
        Assert.Equal("body\r\nmore\r\n", Body(bytes, root.Find([1])));
        Assert.Same(root, root.Find([1]));
        Assert.Null(root.Find([2]));
        Assert.Null(root.Find([1, 1]));
    }

    [Theory]
    [InlineData("Subject: no body\r\n")]
    [InlineData("")]
    [InlineData("\r\n")]
    [InlineData("Content-Type: multipart/mixed; boundary=X\r\n\r\n")]
    [InlineData("Content-Type: multipart/mixed; boundary=X\r\n\r\n--X\r\n--X\r\nContent-Type: text/plain")]
    [InlineData("Content-Type: multipart/mixed\r\n\r\n--X\r\n\r\na\r\n")]
    [InlineData("Content-Type: ;;;=\"\r\nContent-Disposition: \"\r\n\r\nx")]
    public async Task Broken_messages_stay_within_their_bytes(string text)
    {
        var (root, bytes) = await ReadAsync(text);
        void Check(MimePartLayout part)
        {
            Assert.InRange(part.BodyStart, part.HeaderStart, part.BodyEnd);
            Assert.InRange(part.BodyEnd, part.BodyStart, bytes.Length);
            foreach (var child in part.Parts) Check(child);
            if (part.Message is not null) Check(part.Message);
        }
        Check(root);
    }

    [Fact]
    public async Task Nesting_parts_and_header_size_are_bounded()
    {
        var deep = new StringBuilder();
        for (var i = 0; i < 200; i++) deep.Append($"Content-Type: multipart/mixed; boundary=b{i}x\r\n\r\n--b{i}x\r\n");
        var (root, _) = await ReadAsync(deep.ToString());
        var depth = 0;
        for (var part = root; part.Parts.Count > 0; part = part.Parts[0]) depth++;
        Assert.InRange(depth, 1, 20);

        var wide = "Content-Type: multipart/mixed; boundary=w\r\n\r\n" + string.Concat(Enumerable.Repeat("--w\r\n\r\nx\r\n", 5000));
        (root, _) = await ReadAsync(wide);
        Assert.InRange(root.Parts.Count, 1, 1000);

        var (huge, bytes) = await ReadAsync("Subject: " + new string('a', 1_000_000) + "\r\n\r\nbody");
        Assert.InRange(huge.Header.Length, 1, 70_000);
        Assert.Equal("body", Body(bytes, huge));
    }

    [Fact]
    public void Header_fields_are_selected_with_their_continuation_lines()
    {
        var header = "Received: a\r\n b\r\nFrom: x@y.test\r\nSubject: one\r\n\ttwo\r\nX-Other: 1\r\n\r\n"u8;
        Assert.Equal("From: x@y.test\r\nSubject: one\r\n\ttwo\r\n\r\n",
            Encoding.UTF8.GetString(MimeLayout.FilterHeader(header, ["SUBJECT", "from", "Missing"], exclude: false)));
        Assert.Equal("From: x@y.test\r\nSubject: one\r\n\ttwo\r\nX-Other: 1\r\n\r\n",
            Encoding.UTF8.GetString(MimeLayout.FilterHeader(header, ["received"], exclude: true)));
        Assert.Equal("\r\n", Encoding.UTF8.GetString(MimeLayout.FilterHeader(header, ["nothing"], exclude: false)));
    }

    private sealed class Trickle(byte[] data, int chunk) : MemoryStream(data, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, chunk)], ct);
    }
}
