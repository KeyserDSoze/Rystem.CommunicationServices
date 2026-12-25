using System.Text;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class MailMetadataTests
{
    private static Task<MailMetadata> Read(string message) =>
        MailMetadata.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes(message)), CancellationToken.None);

    [Fact]
    public async Task Headers_structure_and_text_are_extracted()
    {
        var metadata = await Read(
            "From: =?utf-8?q?Caff=C3=A8?= <bar@sender.test>\r\nTo: anna@mail.test\r\nCc: ugo@mail.test\r\n" +
            "Subject: =?utf-8?q?Perch=C3=A9?=\r\nMessage-ID: <abc@sender.test>\r\nDate: Fri, 25 Dec 2026 10:00:00 +0100\r\n" +
            "MIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n" +
            "--b\r\nContent-Type: text/html; charset=utf-8\r\n\r\n<style>.x{}</style><p>Ciao <b>Anna</b></p><script>evil()</script>\r\n" +
            "--b\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=setup.exe\r\n" +
            "Content-Transfer-Encoding: base64\r\n\r\nTVqQAAMAAAA=\r\n--b--\r\n");
        Assert.Equal("Perché", metadata.Subject);
        Assert.Contains("Caffè", metadata.Sender);
        Assert.Contains("anna@mail.test", metadata.Recipients);
        Assert.Contains("ugo@mail.test", metadata.Recipients);
        Assert.Equal("abc@sender.test", metadata.MessageId);
        Assert.Equal(DateTimeOffset.Parse("2026-12-25T09:00:00Z"), metadata.SentAt);
        Assert.StartsWith("From: ", Encoding.UTF8.GetString(metadata.Headers));
        Assert.EndsWith("boundary=b\r\n\r\n", Encoding.UTF8.GetString(metadata.Headers));
        Assert.Contains("Ciao", metadata.Body);
        Assert.Contains("Anna", metadata.Body);
        Assert.DoesNotContain("evil", metadata.Body);
        Assert.DoesNotContain(".x{}", metadata.Body);
        Assert.Contains("\"setup.exe\"", metadata.Structure);
        Assert.Equal(["setup.exe"], metadata.FileNames);
        Assert.False(metadata.Opaque);
    }

    [Fact]
    public async Task A_message_too_complex_to_parse_is_kept_opaque()
    {
        var parts = string.Concat(Enumerable.Repeat("--b\r\n\r\nx\r\n", 2500));
        var metadata = await Read("Subject: many\r\nFrom: a@sender.test\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n" + parts + "--b--\r\n");
        Assert.True(metadata.Opaque);
        Assert.Equal("many", metadata.Subject);
        Assert.Null(metadata.Structure);
        Assert.Equal("", metadata.Body);
        Assert.NotEmpty(metadata.Headers);
    }

    [Fact]
    public async Task Text_that_the_database_cannot_hold_is_removed_and_long_text_is_cut()
    {
        var metadata = await Read("Subject: =?utf-8?b?YQBi?=\r\n\r\n" + new string('é', 300_000) + "\r\n");
        Assert.Equal("ab", metadata.Subject);
        Assert.InRange(Encoding.UTF8.GetByteCount(metadata.Body), 200_000, 256 * 1024);
        var huge = await Read("Subject: " + string.Concat(Enumerable.Repeat("x ", 2000)) + "\r\n\r\nx");
        Assert.InRange(huge.Subject!.Length, 1, 1000);
    }

    [Fact]
    public async Task Mutated_messages_never_fail_the_extraction()
    {
        var seed = Encoding.ASCII.GetBytes(
            "From: =?utf-8?b?Qm9i?= <bob@sender.test>\r\nTo: a@mail.test, group: b@mail.test;\r\nSubject: =?x?q?=FF?=\r\n" +
            "Date: Fri, 25 Dec 2026 10:00:00 +0100\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n" +
            "--b\r\nContent-Type: message/rfc822\r\n\r\nContent-Type: text/html; charset=nope\r\n\r\n<a href=x>\r\n" +
            "--b\r\nContent-Type: text/plain\r\nContent-Transfer-Encoding: base64\r\n\r\n!!!=\r\n--b--\r\n");
        var random = new Random(20261225);
        for (var round = 0; round < 500; round++)
        {
            var bytes = seed.ToList();
            for (var change = random.Next(1, 8); change > 0; change--)
            {
                var at = random.Next(bytes.Count);
                switch (random.Next(3))
                {
                    case 0: bytes[at] = (byte)random.Next(256); break;
                    case 1: bytes.RemoveRange(at, Math.Min(random.Next(1, 40), bytes.Count - at)); break;
                    default: bytes.InsertRange(at, bytes.GetRange(at, Math.Min(random.Next(1, 200), bytes.Count - at))); break;
                }
                if (bytes.Count == 0) bytes.Add(0);
            }
            var metadata = await MailMetadata.ReadAsync(new MemoryStream(bytes.ToArray()), CancellationToken.None);
            Assert.InRange(metadata.Headers.Length, 0, 64 * 1024);
            Assert.DoesNotContain('\0', metadata.Body + metadata.Subject + metadata.Sender + metadata.Recipients);
            _ = metadata.ToJson();
        }
    }
}
