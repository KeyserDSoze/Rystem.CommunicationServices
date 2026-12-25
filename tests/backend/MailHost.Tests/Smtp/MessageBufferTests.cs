using System.Buffers;
using System.Security.Cryptography;
using Rystem.CommunicationServices.MailHost.Smtp;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Smtp;

public sealed class MessageBufferTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("rystem-buffer-").FullName;
    public void Dispose() => Directory.Delete(folder, true);

    [Fact]
    public async Task A_small_message_stays_in_memory()
    {
        using var buffer = new MessageBuffer(1000, folder);
        buffer.Write("hello\r\n"u8);
        Assert.Equal((7, false), (buffer.Length, buffer.Spilled));
        using var copy = new MemoryStream();
        await using (var read = buffer.OpenRead()) await read.CopyToAsync(copy);
        Assert.Equal("hello\r\n"u8.ToArray(), copy.ToArray());
    }

    [Theory]
    [InlineData(300_000)]
    [InlineData(65536 * 5)]
    public async Task A_large_one_overflows_into_an_encrypted_file_that_leaves_nothing_behind(int size)
    {
        var expected = RandomNumberGenerator.GetBytes(size);
        // Recognisable bytes that must not appear on disk.
        "SECRET-CONTENT-SECRET-CONTENT"u8.CopyTo(expected.AsSpan(10));
        using var buffer = new MessageBuffer(100_000, folder);
        for (var at = 0; at < size; at += 7001) buffer.Write(expected.AsSpan(at, Math.Min(7001, size - at)));
        Assert.Equal((size, true), (buffer.Length, buffer.Spilled));
        // Unlinked at once: a crash leaves no message behind.
        Assert.Empty(Directory.GetFiles(folder));

        await using var read = buffer.OpenRead();
        Assert.Equal(size, read.Length);
        using var copy = new MemoryStream();
        await read.CopyToAsync(copy);
        Assert.Equal(expected, copy.ToArray());
        read.Position = 150_000;
        var part = new byte[1000];
        await read.ReadExactlyAsync(part);
        Assert.Equal(expected.AsSpan(150_000, 1000).ToArray(), part);
        var open = Directory.GetFiles("/proc/self/fd").Select(x => new FileInfo(x).LinkTarget)
            .Where(x => x?.StartsWith(folder, StringComparison.Ordinal) == true).ToArray();
        Assert.Single(open);
        using var fd = File.OpenRead(Directory.GetFiles("/proc/self/fd").First(x => new FileInfo(x).LinkTarget == open[0]));
        using var disk = new MemoryStream();
        fd.CopyTo(disk);
        Assert.True(disk.Length > 100_000);
        Assert.True(disk.ToArray().AsSpan().IndexOf("SECRET-CONTENT"u8) < 0);
    }
}
