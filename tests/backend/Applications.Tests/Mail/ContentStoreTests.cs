using System.Security.Cryptography;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Configuration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Infrastructures.Storage;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class ContentStoreTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("content").FullName;
    private static CancellationToken Ct => CancellationToken.None;
    private static readonly byte[] KeyOne = Enumerable.Range(1, 32).Select(x => (byte)x).ToArray();
    private static readonly byte[] KeyTwo = Enumerable.Range(101, 32).Select(x => (byte)x).ToArray();

    public void Dispose() => Directory.Delete(root, true);

    private EncryptedContentStore Store(string active = "k1", bool both = true) =>
        new(new LocalContentBackend(root), new ContentKeys(active, both
            ? new Dictionary<string, byte[]> { ["k1"] = KeyOne, ["k2"] = KeyTwo }
            : new Dictionary<string, byte[]> { [active] = active == "k1" ? KeyOne : KeyTwo }));

    /// <summary>A source that cannot seek and hands out small pieces, as a network does.</summary>
    private sealed class Trickle(byte[] data) : Stream
    {
        private int position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var length = Math.Min(Math.Min(count, 7001), data.Length - position);
            Array.Copy(data, position, buffer, offset, length);
            position += length;
            return length;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static ContentKey Key() => new(Guid.NewGuid(), Guid.NewGuid());

    private static async Task<byte[]> ReadAllAsync(IContentStore store, ContentReference reference, long offset = 0)
    {
        await using var stream = await store.OpenReadAsync(reference, offset, Ct);
        var result = new MemoryStream();
        await stream.CopyToAsync(result, Ct);
        return result.ToArray();
    }

    private string File(ContentKey key) =>
        Path.Combine(root, "content", "v1", key.TenantId.ToString("N"), key.ContentId.ToString("N"));

    [Theory]
    [InlineData(1)]
    [InlineData(65535)]
    [InlineData(65536)]
    [InlineData(65537)]
    [InlineData(1_000_000)]
    [InlineData(52_428_800)]
    public async Task Content_round_trips_encrypted_with_length_and_digest(int length)
    {
        var store = Store();
        var data = RandomNumberGenerator.GetBytes(length);
        var key = Key();
        var reference = await store.PutAsync(key, new Trickle(data), length, Ct);
        Assert.Equal(length, reference.Length);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(data)), reference.Sha256);
        Assert.InRange(reference.Envelope.Length, 1, 256);
        Assert.Equal(data, await ReadAllAsync(store, reference));
        var written = await System.IO.File.ReadAllBytesAsync(File(key), Ct);
        if (length >= 32) Assert.Equal(-1, written.AsSpan().IndexOf(data.AsSpan(0, 32)));
    }

    [Fact]
    public async Task Reading_can_start_at_an_offset()
    {
        var store = Store();
        var data = RandomNumberGenerator.GetBytes(200_000);
        var reference = await store.PutAsync(Key(), new MemoryStream(data), data.Length, Ct);
        foreach (var offset in new[] { 1, 65536, 70_000, 199_999, 200_000 })
            Assert.Equal(data[offset..], await ReadAllAsync(store, reference, offset));
    }

    [Fact]
    public async Task Empty_and_oversized_content_leaves_nothing()
    {
        var store = Store();
        var key = Key();
        await Assert.ThrowsAsync<ArgumentException>(() => store.PutAsync(key, new MemoryStream(), 10, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.PutAsync(key, new Trickle(new byte[100_001]), 100_000, Ct));
        Assert.False(System.IO.File.Exists(File(key)));
        Assert.Empty(Directory.GetFiles(root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task An_object_is_never_replaced()
    {
        var store = Store();
        var key = Key();
        var first = await store.PutAsync(key, new MemoryStream([1, 2, 3]), 10, Ct);
        await Assert.ThrowsAsync<ContentUnavailableException>(() => store.PutAsync(key, new MemoryStream([4]), 10, Ct));
        Assert.Equal(new byte[] { 1, 2, 3 }, await ReadAllAsync(store, first));
    }

    [Fact]
    public async Task Altered_truncated_swapped_or_missing_content_is_refused()
    {
        var store = Store();
        var data = RandomNumberGenerator.GetBytes(150_000);
        var key = Key();
        var reference = await store.PutAsync(key, new MemoryStream(data), data.Length, Ct);
        var original = await System.IO.File.ReadAllBytesAsync(File(key), Ct);
        async Task Refused(byte[] bytes, ContentReference with)
        {
            await System.IO.File.WriteAllBytesAsync(File(key), bytes, Ct);
            await Assert.ThrowsAsync<ContentIntegrityException>(() => ReadAllAsync(store, with));
        }
        var altered = original.ToArray();
        altered[100] ^= 1;
        await Refused(altered, reference);
        await Refused(original[..65552], reference);                  // whole first chunk, not final
        await Refused(original[..^1], reference);
        await Refused(original.Concat(new byte[] { 0 }).ToArray(), reference);
        await Refused([.. original[65552..131104], .. original[..65552], .. original[131104..]], reference);  // reordered
        await Refused(original, reference with { Length = data.Length - 1 });
        // Another tenant's key context cannot open it.
        var other = reference with { Key = new(Guid.NewGuid(), key.ContentId) };
        Directory.CreateDirectory(Path.GetDirectoryName(File(other.Key))!);
        await System.IO.File.WriteAllBytesAsync(File(other.Key), original, Ct);
        await Assert.ThrowsAsync<ContentIntegrityException>(() => ReadAllAsync(store, other));
        System.IO.File.Delete(File(key));
        await Assert.ThrowsAsync<ContentIntegrityException>(() => ReadAllAsync(store, reference));
    }

    [Fact]
    public async Task Retired_keys_stay_readable_and_unknown_keys_do_not_open()
    {
        var reference = await Store("k1").PutAsync(Key(), new MemoryStream([9, 8, 7]), 10, Ct);
        Assert.Equal(new byte[] { 9, 8, 7 }, await ReadAllAsync(Store("k2"), reference));
        await Assert.ThrowsAsync<ContentIntegrityException>(() => ReadAllAsync(Store("k2", both: false), reference));
    }

    [Fact]
    public async Task Delete_is_idempotent()
    {
        var store = Store();
        var key = Key();
        await store.PutAsync(key, new MemoryStream([1]), 10, Ct);
        await store.DeleteAsync(key, Ct);
        await store.DeleteAsync(key, Ct);
        Assert.False(System.IO.File.Exists(File(key)));
    }

    [Fact]
    public async Task Local_files_are_private()
    {
        if (OperatingSystem.IsWindows()) return;
        var store = Store();
        var key = Key();
        await store.PutAsync(key, new MemoryStream([1]), 10, Ct);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, System.IO.File.GetUnixFileMode(File(key)));
    }

    [Theory]
    [InlineData("Testing", null, null, true)]
    [InlineData("Production", null, null, false)]
    [InlineData("Production", "true", null, true)]
    [InlineData("Testing", null, "short", false)]
    public void Local_storage_is_refused_in_production_unless_the_operator_accepts_it(string environment, string? allow,
        string? badKey, bool accepted)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ContentStorage:Mode"] = "Local",
            ["ContentStorage:Local:Path"] = root,
            ["ContentStorage:Local:AllowInProduction"] = allow,
            ["ContentStorage:Encryption:ActiveKeyId"] = "k1",
            ["ContentStorage:Encryption:Keys:k1"] = badKey ?? Convert.ToBase64String(KeyOne)
        }).Build();
        var production = environment == "Production";
        if (accepted) Assert.NotNull(ContentStorageConfiguration.Create(configuration, production));
        else Assert.Throws<InvalidOperationException>(() => ContentStorageConfiguration.Create(configuration, production));
    }

    [Fact]
    public void Storage_is_off_without_a_mode()
    {
        Assert.Null(ContentStorageConfiguration.Create(new ConfigurationBuilder().Build(), true));
    }

    private sealed class Container(string uri) : BlobContainerClient(new Uri(uri))
    {
        public Dictionary<string, Blob> Blobs { get; } = [];
        public override BlobClient GetBlobClient(string blobName) =>
            Blobs.TryGetValue(blobName, out var blob) ? blob : Blobs[blobName] = new Blob();
    }

    private sealed class Blob : BlobClient
    {
        public byte[]? Bytes;
        public int Error;
        public Exception? Failure, ReadFailure;
        public ETag? IfNoneMatch;
        public override async Task<Response<BlobContentInfo>> UploadAsync(Stream content, BlobUploadOptions options,
            CancellationToken cancellationToken = default)
        {
            IfNoneMatch = options.Conditions?.IfNoneMatch;
            if (Failure is not null) throw Failure;
            if (Error != 0) throw new RequestFailedException(Error, "synthetic private detail");
            if (Bytes is not null) throw new RequestFailedException(409, "exists");
            var copy = new MemoryStream();
            await content.CopyToAsync(copy, cancellationToken);
            Bytes = copy.ToArray();
            return null!;
        }
        public override Task<Response<BlobDownloadStreamingResult>> DownloadStreamingAsync(
            BlobDownloadOptions? options = null, CancellationToken cancellationToken = default)
        {
            if (Failure is not null) throw Failure;
            if (Bytes is null) throw new RequestFailedException(404, "synthetic private detail");
            var offset = (int)(options?.Range.Offset ?? 0);
            return Task.FromResult(Response.FromValue(
                BlobsModelFactory.BlobDownloadStreamingResult(ReadFailure is null ? new MemoryStream(Bytes[offset..])
                    : new Broken(ReadFailure)), null!));
        }
        public override Task<Response<bool>> DeleteIfExistsAsync(DeleteSnapshotsOption snapshotsOption = default,
            BlobRequestConditions? conditions = null, CancellationToken cancellationToken = default)
        {
            if (Failure is not null) throw Failure;
            var existed = Bytes is not null;
            Bytes = null;
            return Task.FromResult(Response.FromValue(existed, null!));
        }
    }

    private sealed class Broken(Exception failure) : MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count) => throw failure;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => throw failure;
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => throw failure;
    }

    private sealed class NothingToRemove : IContentRetentionStore, IMailMaintenanceStore
    {
        public Task<IReadOnlyList<ContentKey>> ClaimAsync(int batch, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ContentKey>>([]);
        public Task ConfirmAsync(ContentKey key, CancellationToken ct) => Task.CompletedTask;
        public Task<int> ExpireAsync(int limit, CancellationToken ct) => Task.FromResult(0);
        public Task<IReadOnlyList<PurgeableContent>> ClaimContentAsync(int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PurgeableContent>>([]);
        public Task<bool> ForgetContentAsync(PurgeableContent content, CancellationToken ct) => Task.FromResult(true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cleanup_removes_what_a_killed_process_left_of_a_write(bool mail)
    {
        var store = Store();
        var key = Key();
        await store.PutAsync(key, new MemoryStream(new byte[10]), 10, Ct);
        string Left(string name, TimeSpan age)
        {
            var path = File(key with { ContentId = Guid.NewGuid() }) + name;
            System.IO.File.WriteAllText(path, "partial ciphertext");
            System.IO.File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
            return path;
        }
        var old = Left(".tmp-" + Guid.NewGuid().ToString("N"), TimeSpan.FromHours(2));
        // A write that may still be going on, and a stored object, however old.
        var recent = Left(".tmp-" + Guid.NewGuid().ToString("N"), TimeSpan.FromMinutes(10));
        System.IO.File.SetLastWriteTimeUtc(File(key), DateTime.UtcNow - TimeSpan.FromDays(30));

        if (mail) await new MailMaintenanceService(new NothingToRemove(), store).RunAsync(Ct);
        else await new ContentRetentionService(new NothingToRemove(), store).RunCycleAsync(Ct);

        Assert.False(System.IO.File.Exists(old));
        Assert.True(System.IO.File.Exists(recent));
        Assert.True(System.IO.File.Exists(File(key)));
    }

    [Fact]
    public async Task A_folder_that_holds_nothing_yet_has_nothing_left_over()
    {
        var empty = new LocalContentBackend(Path.Combine(root, "not-there"));
        await new ContentRetentionService(new NothingToRemove(), new EncryptedContentStore(empty,
            new ContentKeys("k1", new Dictionary<string, byte[]> { ["k1"] = KeyOne }))).RunCycleAsync(Ct);
    }

    [Fact]
    public async Task Every_way_Azure_storage_fails_is_the_store_being_unavailable()
    {
        var container = new Container("https://storage.example.test/content");
        var store = new EncryptedContentStore(new AzureBlobContentBackend(container),
            new ContentKeys("k1", new Dictionary<string, byte[]> { ["k1"] = KeyOne }));
        var data = RandomNumberGenerator.GetBytes(1000);
        var key = Key();
        var reference = await store.PutAsync(key, new MemoryStream(data), data.Length, Ct);
        var blob = container.Blobs[$"content/v1/{key.TenantId:N}/{key.ContentId:N}"];
        const string detail = "synthetic private detail";
        // What the SDK throws when its retries are used up, when no token can be had, and when the network gives out.
        Exception[] failures =
        [
            new AggregateException("Retry failed after 4 tries.", new RequestFailedException(500, detail), new IOException(detail)),
            new Azure.Identity.AuthenticationFailedException(detail),
            new Azure.Identity.CredentialUnavailableException(detail),
            new HttpRequestException(detail),
            new IOException(detail),
            new TaskCanceledException(detail)
        ];
        foreach (var failure in failures)
        {
            blob.Failure = failure;
            foreach (var call in new Func<Task>[]
            {
                () => store.PutAsync(key, new MemoryStream(data), data.Length, Ct),
                () => ReadAllAsync(store, reference),
                () => store.DeleteAsync(key, Ct)
            })
            {
                var error = await Assert.ThrowsAsync<ContentUnavailableException>(call);
                Assert.DoesNotContain(detail, error.ToString(), StringComparison.Ordinal);
            }
            // And in the middle of a download.
            (blob.Failure, blob.ReadFailure) = (null, failure);
            await Assert.ThrowsAsync<ContentUnavailableException>(() => ReadAllAsync(store, reference));
            blob.ReadFailure = null;
        }
        // The caller's own cancellation stays a cancellation.
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        blob.Failure = new OperationCanceledException(cancelled.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.DeleteAsync(key, cancelled.Token));
    }

    [Fact]
    public async Task Azure_blobs_are_created_once_read_from_an_offset_and_errors_stay_private()
    {
        var container = new Container("https://storage.example.test/content");
        var store = new EncryptedContentStore(new AzureBlobContentBackend(container),
            new ContentKeys("k1", new Dictionary<string, byte[]> { ["k1"] = KeyOne }));
        var data = RandomNumberGenerator.GetBytes(200_000);
        var key = Key();
        var reference = await store.PutAsync(key, new MemoryStream(data), data.Length, Ct);
        var blob = container.Blobs[$"content/v1/{key.TenantId:N}/{key.ContentId:N}"];
        Assert.Equal(ETag.All, blob.IfNoneMatch);
        Assert.Equal(data, await ReadAllAsync(store, reference));
        Assert.Equal(data[100_000..], await ReadAllAsync(store, reference, 100_000));
        await store.DeleteAsync(key, Ct);
        await store.DeleteAsync(key, Ct);
        await Assert.ThrowsAsync<ContentIntegrityException>(() => ReadAllAsync(store, reference));
        blob.Error = 403;
        var error = await Assert.ThrowsAsync<ContentUnavailableException>(
            () => store.PutAsync(key, new MemoryStream(data), data.Length, Ct));
        Assert.DoesNotContain("synthetic", error.ToString(), StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => new AzureBlobContentBackend(new Container("http://storage.example.test/c")));
    }
}
