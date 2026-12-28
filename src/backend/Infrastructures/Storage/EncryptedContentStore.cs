using Rystem.CommunicationServices.Infrastructures.Cloud;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Amazon.Runtime;
using Amazon.S3;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Configuration;
using Rystem.CommunicationServices.Business.Mail;

namespace Rystem.CommunicationServices.Infrastructures.Storage;

/// <summary>Encrypts before anything leaves the process and verifies on the way back (001-FR-009).</summary>
public sealed class EncryptedContentStore(IContentObjectBackend backend, ContentKeys keys) : IContentStore
{
    internal static string Name(ContentKey key) => $"content/v1/{key.TenantId:N}/{key.ContentId:N}";

    public async Task<ContentReference> PutAsync(ContentKey key, Stream content, long maximumLength, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (key.TenantId == Guid.Empty || key.ContentId == Guid.Empty) throw new ArgumentException("A content key is needed.");
        var (envelope, dataKey, prefix) = ContentEncryption.Create(keys, key);
        try
        {
            await using var sealing = new Sealing(content, maximumLength, dataKey, prefix, key);
            try { await backend.PutAsync(Name(key), sealing, ct); }
            catch (Exception) when (sealing.Refused is not null) { throw sealing.Refused; }
            if (sealing.Refused is not null) throw sealing.Refused;
            return new(key, sealing.Length_, sealing.Digest(), envelope);
        }
        finally { CryptographicOperations.ZeroMemory(dataKey); }
    }

    public async Task<Stream> OpenReadAsync(ContentReference reference, long offset, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        var (dataKey, prefix) = ContentEncryption.Open(keys, reference.Key, reference.Envelope);
        if (offset >= reference.Length) return new MemoryStream([], writable: false);
        var index = offset / ContentEncryption.ChunkBytes;
        var source = await backend.OpenAsync(Name(reference.Key), index * ContentEncryption.SealedChunkBytes, ct)
            ?? throw new ContentIntegrityException();
        return new Opening(source, dataKey, prefix, reference, index, (int)(offset % ContentEncryption.ChunkBytes), offset);
    }

    public Task DeleteAsync(ContentKey key, CancellationToken ct) => backend.DeleteAsync(Name(key), ct);
    public Task RemoveLeftoversAsync(TimeSpan olderThan, CancellationToken ct) => backend.RemoveLeftoversAsync(olderThan, ct);

    private static async Task<int> FillAsync(Stream source, Memory<byte> buffer, CancellationToken ct)
    {
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await source.ReadAsync(buffer[length..], ct);
            if (read == 0) break;
            length += read;
        }
        return length;
    }

    private abstract class ReadOnlyStream : Stream
    {
        public sealed override bool CanRead => true;
        public sealed override bool CanSeek => false;
        public sealed override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public sealed override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public sealed override void Flush() { }
        public sealed override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public sealed override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public sealed override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public sealed override void SetLength(long value) => throw new NotSupportedException();
        public sealed override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Ciphertext pulled by the backend. One chunk is read ahead, so the last one is known to be last.</summary>
    private sealed class Sealing(Stream source, long maximum, byte[] dataKey, byte[] prefix, ContentKey key) : ReadOnlyStream
    {
        private readonly AesGcm cipher = new(dataKey, ContentEncryption.TagBytes);
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private byte[] current = new byte[ContentEncryption.ChunkBytes], next = new byte[ContentEncryption.ChunkBytes];
        private readonly byte[] output = new byte[ContentEncryption.SealedChunkBytes];
        private int currentLength = -1, outputStart, outputEnd;
        private long index;
        private bool done;

        public long Length_ { get; private set; }
        public Exception? Refused { get; private set; }
        public string Digest() => Convert.ToHexStringLower(hash.GetCurrentHash());

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (outputStart == outputEnd && !done) await NextAsync(ct);
            var count = Math.Min(buffer.Length, outputEnd - outputStart);
            output.AsSpan(outputStart, count).CopyTo(buffer.Span);
            outputStart += count;
            return count;
        }

        private async Task NextAsync(CancellationToken ct)
        {
            if (currentLength < 0) currentLength = await TakeAsync(current, ct);
            if (currentLength == 0 && index == 0) throw Refuse("Empty content.");
            var following = currentLength < current.Length ? 0 : await TakeAsync(next, ct);
            var final = following == 0;
            ContentEncryption.Seal(cipher, prefix, key, index++, final, current.AsSpan(0, currentLength), output);
            outputStart = 0;
            outputEnd = currentLength + ContentEncryption.TagBytes;
            (current, next) = (next, current);
            currentLength = following;
            done = final;
        }

        private async Task<int> TakeAsync(byte[] buffer, CancellationToken ct)
        {
            var length = await FillAsync(source, buffer, ct);
            Length_ += length;
            if (Length_ > maximum) throw Refuse("The content is larger than allowed.");
            hash.AppendData(buffer, 0, length);
            return length;
        }

        private ArgumentException Refuse(string message)
        {
            var refused = new ArgumentException(message);
            Refused = refused;
            return refused;
        }

        protected override void Dispose(bool disposing)
        {
            cipher.Dispose();
            hash.Dispose();
            CryptographicOperations.ZeroMemory(current);
            CryptographicOperations.ZeroMemory(next);
            base.Dispose(disposing);
        }
    }

    private sealed class Opening : ReadOnlyStream
    {
        private readonly Stream source;
        private readonly AesGcm cipher;
        private readonly byte[] prefix;
        private readonly ContentReference reference;
        private readonly IncrementalHash? hash;
        private byte[] current = new byte[ContentEncryption.SealedChunkBytes], next = new byte[ContentEncryption.SealedChunkBytes];
        private readonly byte[] plain = new byte[ContentEncryption.ChunkBytes];
        private int currentLength = -1, plainStart, plainEnd, skip;
        private long index, total;
        private bool done;

        public Opening(Stream source, byte[] dataKey, byte[] prefix, ContentReference reference, long index, int skip, long offset)
        {
            this.source = source;
            this.prefix = prefix;
            this.reference = reference;
            this.index = index;
            this.skip = skip;
            total = offset - skip;
            cipher = new AesGcm(dataKey, ContentEncryption.TagBytes);
            CryptographicOperations.ZeroMemory(dataKey);
            if (offset == 0) hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            while (plainStart == plainEnd && !done) await NextAsync(ct);
            var count = Math.Min(buffer.Length, plainEnd - plainStart);
            plain.AsSpan(plainStart, count).CopyTo(buffer.Span);
            plainStart += count;
            return count;
        }

        private async Task NextAsync(CancellationToken ct)
        {
            int following;
            try
            {
                if (currentLength < 0) currentLength = await FillAsync(source, current, ct);
                following = currentLength < current.Length ? 0 : await FillAsync(source, next, ct);
            }
            // A download breaks off in the ways of whichever store it comes from.
            catch (Exception ex) when (AzureBlobContentBackend.Unavailable(ex, ct)) { throw new ContentUnavailableException(); }
            var final = following == 0;
            ContentEncryption.Open(cipher, prefix, reference.Key, index++, final, current.AsSpan(0, currentLength), plain);
            var length = currentLength - ContentEncryption.TagBytes;
            total += length;
            hash?.AppendData(plain, 0, length);
            plainStart = Math.Min(skip, length);
            plainEnd = length;
            skip = 0;
            (current, next) = (next, current);
            currentLength = following;
            if (!final) return;
            done = true;
            if (total != reference.Length || hash is not null &&
                !string.Equals(Convert.ToHexStringLower(hash.GetCurrentHash()), reference.Sha256, StringComparison.Ordinal))
            {
                plainEnd = plainStart;
                throw new ContentIntegrityException();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) source.Dispose();
            cipher.Dispose();
            hash?.Dispose();
            CryptographicOperations.ZeroMemory(plain);
            base.Dispose(disposing);
        }
    }
}

/// <summary>Content storage settings, read the same way by every process. Off without a mode.</summary>
public static class ContentStorageConfiguration
{
    /// <summary>For the process that only removes content: it is given no encryption key.</summary>
    public static IContentDeleter? CreateDeleter(IConfiguration configuration, bool production) =>
        Backend(configuration, production) is { } backend ? new Deleter(backend) : null;

    public static IContentStore? Create(IConfiguration configuration, bool production)
    {
        if (string.IsNullOrEmpty(configuration["ContentStorage:Mode"])) return null;
        var keys = Keys(configuration);
        return new EncryptedContentStore(Backend(configuration, production)!, keys);
    }

    private static IContentObjectBackend? Backend(IConfiguration configuration, bool production)
    {
        var mode = configuration["ContentStorage:Mode"];
        if (string.IsNullOrEmpty(mode)) return null;
        if (mode.Equals("Local", StringComparison.Ordinal))
        {
            if (production && !string.Equals(configuration["ContentStorage:Local:AllowInProduction"], "true", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    "Local content storage needs ContentStorage:Local:AllowInProduction=true in production: one server, one backed-up volume.");
            var path = configuration["ContentStorage:Local:Path"];
            if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path))
                throw new InvalidOperationException("ContentStorage:Local:Path is an absolute folder.");
            return new LocalContentBackend(path);
        }
        if (mode.Equals("AzureManagedIdentity", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(configuration["ContentStorage:Azure:ContainerUri"], UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps || uri.Query.Length > 0 || uri.UserInfo.Length > 0)
                throw new InvalidOperationException("ContentStorage:Azure:ContainerUri is the HTTPS address of a private container.");
            var credential = AzureIdentity.Read(configuration)
                .Credential(configuration["ContentStorage:Azure:ManagedIdentityClientId"]);
            return new AzureBlobContentBackend(new BlobContainerClient(uri, credential));
        }
        if (mode.Equals("S3Compatible", StringComparison.Ordinal)) return S3(configuration);
        throw new InvalidOperationException("ContentStorage:Mode is Local, AzureManagedIdentity or S3Compatible.");
    }

    /// <summary>An endpoint and credentials the operator names: no ambient credential chain.</summary>
    private static S3ContentBackend S3(IConfiguration configuration)
    {
        var region = configuration["ContentStorage:S3:Region"];
        var bucket = configuration["ContentStorage:S3:Bucket"];
        var access = configuration["ContentStorage:S3:AccessKey"];
        var secret = configuration["ContentStorage:S3:SecretKey"];
        if (!Uri.TryCreate(configuration["ContentStorage:S3:Endpoint"], UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme != Uri.UriSchemeHttps || endpoint.HostNameType != UriHostNameType.Dns || endpoint.IsLoopback ||
            endpoint.UserInfo.Length > 0 || endpoint.AbsolutePath != "/" || endpoint.Query.Length > 0 ||
            endpoint.Fragment.Length > 0 || !Matches(region, @"\A[a-z0-9][a-z0-9-]{0,62}\z") ||
            !Matches(bucket, @"\A[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]\z") || !Matches(access, @"\A[!-~]{3,128}\z") ||
            !Matches(secret, @"\A[!-~]{8,256}\z"))
            throw new InvalidOperationException(
                "ContentStorage:S3 needs an HTTPS Endpoint by name, a Region, a Bucket, an AccessKey and a SecretKey.");
        return new S3ContentBackend(new AmazonS3Client(new BasicAWSCredentials(access, secret), new AmazonS3Config
        {
            ServiceURL = endpoint.AbsoluteUri, AuthenticationRegion = region, ForcePathStyle = true,
            MaxErrorRetry = 2, Timeout = TimeSpan.FromMinutes(2)
        }), bucket!);
    }

    private static bool Matches(string? value, string pattern) =>
        value is not null && Regex.IsMatch(value, pattern, RegexOptions.CultureInvariant);

    private sealed class Deleter(IContentObjectBackend backend) : IContentDeleter
    {
        public Task DeleteAsync(ContentKey key, CancellationToken ct) => backend.DeleteAsync(EncryptedContentStore.Name(key), ct);
        public Task RemoveLeftoversAsync(TimeSpan olderThan, CancellationToken ct) => backend.RemoveLeftoversAsync(olderThan, ct);
    }

    private static ContentKeys Keys(IConfiguration configuration)
    {
        var active = configuration["ContentStorage:Encryption:ActiveKeyId"];
        var keys = configuration.GetSection("ContentStorage:Encryption:Keys").GetChildren().ToDictionary(x => x.Key, x =>
        {
            var key = new byte[32];
            return Convert.TryFromBase64String(x.Value ?? "", key, out var length) && length == 32
                ? key : throw new InvalidOperationException("Content encryption keys are 32 bytes in base64.");
        }, StringComparer.Ordinal);
        if (string.IsNullOrEmpty(active) || !keys.ContainsKey(active))
            throw new InvalidOperationException("ContentStorage:Encryption needs ActiveKeyId and that key.");
        try { return new(active, keys); }
        catch (ArgumentException) { throw new InvalidOperationException("Content key IDs are 1 to 32 ASCII letters, digits, '.', '_' or '-'."); }
    }
}
