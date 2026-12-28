using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>Where a large message waits while it is signed and sent (001-FR-015).</summary>
public sealed class OutboundSpoolTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "rystem-spool-test-" + Guid.NewGuid().ToString("N"));
    private static CancellationToken Ct => CancellationToken.None;
    private const long MiB = 1024 * 1024;

    public void Dispose()
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    private static byte[] Marked(int length)
    {
        var content = RandomNumberGenerator.GetBytes(length);
        for (var at = 0; at + 64 < length; at += 4096) Encoding.ASCII.GetBytes("plaintext-marker").CopyTo(content, at);
        return content;
    }

    private static byte[] Read(Stream stream)
    {
        using var copy = new MemoryStream();
        stream.CopyTo(copy, 1234);
        return copy.ToArray();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(65536)]
    [InlineData(65537)]
    [InlineData(300_001)]
    public async Task What_is_written_is_read_again_as_often_and_from_wherever_it_is_needed(int length)
    {
        var content = Marked(length);
        var spool = new OutboundSpool(folder);
        using var mime = await spool.WriteAsync(async (target, ct) =>
        {
            var half = length / 2;
            for (var at = 0; at < half; at += 7001) target.Write(content.AsSpan(at, Math.Min(7001, half - at)));
            await target.WriteAsync(content.AsMemory(half), ct);
        }, length, Ct);
        Assert.Equal(length, mime.Length);
        Assert.Empty(Directory.GetFiles(folder));
        using var first = mime.Open();
        using var second = mime.Open();
        Assert.True(first.CanSeek);
        Assert.False(first.CanWrite);
        Assert.Equal(length, first.Length);
        Assert.Equal(content, Read(first));
        Assert.Equal(content, Read(second));
        first.Position = length / 3;
        Assert.Equal(content.AsSpan(length / 3).ToArray(), Read(first));
        second.Seek(-1, SeekOrigin.End);
        Assert.Equal(content[^1], second.ReadByte());
        Assert.Equal(-1, second.ReadByte());
    }

    [Fact]
    public async Task Nothing_readable_is_ever_on_disk_and_nothing_stays_behind()
    {
        var spool = new OutboundSpool(folder);
        var content = Marked(200_000);
        byte[]? onDisk = null;
        UnixFileMode? mode = null, directory = null;
        using (await spool.WriteAsync(async (target, ct) =>
        {
            await target.WriteAsync(content, ct);
            // Seen while it is written; afterwards it has no name any more.
            foreach (var path in Directory.GetFiles(folder))
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                onDisk = Read(file);
                if (!OperatingSystem.IsWindows()) mode = File.GetUnixFileMode(path);
            }
        }, content.Length, Ct))
        {
            if (!OperatingSystem.IsWindows())
            {
                directory = File.GetUnixFileMode(folder);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, directory);
                Assert.NotNull(onDisk);
                Assert.DoesNotContain("plaintext-marker", Encoding.Latin1.GetString(onDisk), StringComparison.Ordinal);
            }
        }
        await Assert.ThrowsAsync<ArgumentException>(() => spool.WriteAsync(
            async (target, ct) => await target.WriteAsync(content, ct), content.Length - 1, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => spool.WriteAsync(async (target, ct) =>
        {
            await target.WriteAsync(content, ct);
            throw new InvalidOperationException("synthetic");
        }, content.Length, Ct));
        Assert.Empty(Directory.GetFiles(folder));
    }

    [Fact]
    public async Task Attempts_wait_their_turn_until_the_spool_has_room()
    {
        var spool = new OutboundSpool(folder, 10 * MiB);
        var first = await spool.ReserveAsync(6 * MiB, Ct);
        var second = spool.ReserveAsync(6 * MiB, Ct);
        // Who came first is served first, so that a large message is not passed over for ever.
        var third = spool.ReserveAsync(MiB, Ct);
        await Task.Delay(100);
        Assert.False(second.IsCompleted);
        Assert.False(third.IsCompleted);
        first.Dispose();
        using var taken = await second.WaitAsync(TimeSpan.FromSeconds(5));
        using var also = await third.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Waiting_for_room_ends_when_the_caller_stops_waiting()
    {
        var spool = new OutboundSpool(folder, 10 * MiB);
        using var held = await spool.ReserveAsync(long.MaxValue, Ct);
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => spool.ReserveAsync(MiB, stop.Token));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("143")]
    [InlineData("1048577")]
    public void A_spool_too_small_for_the_largest_message_stops_the_process(string size)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["EmailOutbox:SpoolDirectory"] = folder, ["EmailOutbox:SpoolSizeMiB"] = size }).Build();
        var refused = Assert.Throws<InvalidOperationException>(() => OutboundSpoolConfiguration.Create(configuration));
        Assert.Contains("EmailOutbox:SpoolSizeMiB", refused.Message);
    }

    [Fact]
    public void A_spool_holds_no_more_than_the_file_system_under_it()
    {
        var spool = new OutboundSpool(folder, long.MaxValue);
        Assert.Equal(new DriveInfo(folder).TotalSize, spool.Capacity);
    }

    [Fact]
    public async Task A_disposed_message_is_gone_and_leftovers_of_a_crash_are_removed_at_start()
    {
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "spool-left-behind"), "encrypted leftovers");
        await File.WriteAllTextAsync(Path.Combine(folder, "unrelated"), "not ours");
        var spool = new OutboundSpool(folder);
        Assert.Equal(["unrelated"], Directory.GetFiles(folder).Select(Path.GetFileName));
        var mime = await spool.WriteAsync(async (target, ct) => await target.WriteAsync(new byte[10], ct), 10, Ct);
        var view = mime.Open();
        mime.Dispose();
        mime.Dispose();
        Assert.ThrowsAny<ObjectDisposedException>(() => mime.Open());
        Assert.ThrowsAny<ObjectDisposedException>(() => view.ReadByte());
    }
}
