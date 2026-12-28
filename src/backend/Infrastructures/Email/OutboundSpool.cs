using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Win32.SafeHandles;
using Rystem.CommunicationServices.Business.Email;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>Private temporary files for large messages (001-FR-015). Only ciphertext reaches the disk, under a key that
/// exists in memory alone, and a finished file has no name any more: nothing survives the process. A file left by a crash
/// while it was written is removed at the next start and could not be read anyway.</summary>
public sealed class OutboundSpool
{
    private const string Prefix = "spool-";
    private const int ChunkLength = 64 * 1024, TagLength = 16;
    private const UnixFileMode OwnerFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private readonly string folder;

    public OutboundSpool(string directory)
    {
        folder = Path.GetFullPath(directory);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, OwnerFile | UnixFileMode.UserExecute);
        foreach (var leftover in Directory.EnumerateFiles(folder, Prefix + "*")) File.Delete(leftover);
    }

    /// <exception cref="ArgumentException">More than <paramref name="maximumLength"/> bytes were written.</exception>
    public async Task<IOutboundMime> WriteAsync(Func<Stream, CancellationToken, Task> write, long maximumLength, CancellationToken ct)
    {
        var path = Path.Combine(folder, Prefix + Guid.NewGuid().ToString("N"));
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite,
            Share = FileShare.ReadWrite | FileShare.Delete, BufferSize = 0
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = OwnerFile;
        var file = new FileStream(path, options);
        var spooled = new Spooled(file);
        try
        {
            using var writer = new Writer(spooled, maximumLength);
            await write(writer, ct);
            writer.Complete();
            return spooled;
        }
        catch
        {
            spooled.Dispose();
            throw;
        }
        finally { File.Delete(path); }
    }

    private static void Nonce(Span<byte> nonce, long chunk)
    {
        nonce.Clear();
        BinaryPrimitives.WriteInt64BigEndian(nonce[4..], chunk);
    }

    private sealed class Spooled : IOutboundMime
    {
        private readonly FileStream file;
        private readonly AesGcm cipher;
        private readonly Lock gate = new();
        private bool disposed;

        public Spooled(FileStream file)
        {
            this.file = file;
            var key = RandomNumberGenerator.GetBytes(32);
            cipher = new AesGcm(key, TagLength);
            CryptographicOperations.ZeroMemory(key);
        }

        public long Length { get; private set; }

        private SafeFileHandle Handle => file.SafeFileHandle;

        // Every chunk is written once, so its number is a nonce that is never used twice under this key.
        public void Append(long chunk, ReadOnlySpan<byte> plain, byte[] sealedChunk)
        {
            Span<byte> nonce = stackalloc byte[12];
            Nonce(nonce, chunk);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                cipher.Encrypt(nonce, plain, sealedChunk.AsSpan(0, plain.Length), sealedChunk.AsSpan(plain.Length, TagLength));
                RandomAccess.Write(Handle, sealedChunk.AsSpan(0, plain.Length + TagLength), chunk * (ChunkLength + TagLength));
                Length += plain.Length;
            }
        }

        public int ReadChunk(long chunk, byte[] plain, byte[] sealedChunk)
        {
            var length = (int)Math.Min(ChunkLength, Length - chunk * ChunkLength);
            Span<byte> nonce = stackalloc byte[12];
            Nonce(nonce, chunk);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                var at = chunk * (ChunkLength + TagLength);
                for (var read = 0; read < length + TagLength;)
                {
                    var count = RandomAccess.Read(Handle, sealedChunk.AsSpan(read, length + TagLength - read), at + read);
                    if (count == 0) throw new IOException("The spooled message is incomplete.");
                    read += count;
                }
                cipher.Decrypt(nonce, sealedChunk.AsSpan(0, length), sealedChunk.AsSpan(length, TagLength), plain.AsSpan(0, length));
            }
            return length;
        }

        public Stream Open()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return new View(this);
        }

        public void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(disposed, this);

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                cipher.Dispose();
                file.Dispose();
            }
        }
    }

    private sealed class Writer(Spooled target, long maximumLength) : Stream
    {
        private readonly byte[] plain = new byte[ChunkLength], sealedChunk = new byte[ChunkLength + TagLength];
        private int buffered;
        private long chunk, written;
        private bool complete;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => !complete;
        public override long Length => written;
        public override long Position { get => written; set => throw new NotSupportedException(); }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(complete, this);
            if (buffer.Length > maximumLength - written)
                throw new ArgumentException("The message is larger than expected.", nameof(buffer));
            written += buffer.Length;
            while (!buffer.IsEmpty)
            {
                var count = Math.Min(buffer.Length, ChunkLength - buffered);
                buffer[..count].CopyTo(plain.AsSpan(buffered));
                buffered += count;
                buffer = buffer[count..];
                if (buffered == ChunkLength) Seal();
            }
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        private void Seal()
        {
            target.Append(chunk++, plain.AsSpan(0, buffered), sealedChunk);
            buffered = 0;
        }

        public void Complete()
        {
            if (complete) return;
            if (buffered > 0) Seal();
            complete = true;
            CryptographicOperations.ZeroMemory(plain);
        }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class View(Spooled source) : Stream
    {
        private readonly byte[] plain = new byte[ChunkLength], sealedChunk = new byte[ChunkLength + TagLength];
        private long position, cached = -1;
        private int cachedLength;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => source.Length;

        public override long Position
        {
            get => position;
            set
            {
                ArgumentOutOfRangeException.ThrowIfNegative(value);
                position = value;
            }
        }

        public override int Read(Span<byte> buffer)
        {
            source.ThrowIfDisposed();
            if (buffer.IsEmpty || position >= source.Length) return 0;
            var chunk = position / ChunkLength;
            if (chunk != cached)
            {
                cachedLength = source.ReadChunk(chunk, plain, sealedChunk);
                cached = chunk;
            }
            var at = (int)(position % ChunkLength);
            var count = Math.Min(buffer.Length, cachedLength - at);
            plain.AsSpan(at, count).CopyTo(buffer);
            position += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => position + offset,
            _ => source.Length + offset
        };

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>Where a process that reads stored content spools the messages it sends.</summary>
public static class OutboundSpoolConfiguration
{
    public static OutboundSpool Create(IConfiguration configuration)
    {
        var path = configuration["EmailOutbox:SpoolDirectory"];
        if (string.IsNullOrEmpty(path)) return new(Path.Combine(Path.GetTempPath(), "rystem-spool"));
        return Path.IsPathFullyQualified(path) ? new(path)
            : throw new InvalidOperationException("EmailOutbox:SpoolDirectory is an absolute folder.");
    }
}
