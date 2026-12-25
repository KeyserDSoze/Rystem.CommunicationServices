using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Rystem.CommunicationServices.MailHost.Smtp;

/// <summary>The data of one transaction (004-FR-027): memory up to a bound, then a file encrypted with a key that
/// exists only in this process. The file is unlinked as soon as it is opened, so nothing survives the transaction or
/// a crash. It is not a queue.</summary>
public sealed class MessageBuffer(int memoryLimit, string directory) : IBufferWriter<byte>, IDisposable
{
    private const int ChunkBytes = 64 * 1024, TagBytes = 16;
    private static readonly byte[] ProcessKey = RandomNumberGenerator.GetBytes(32);
    private static long nonces;
    private readonly List<byte[]> memory = [];
    private readonly List<long> sealedNonces = [];
    private byte[]? chunk;
    private int filled;
    private FileStream? file;
    private AesGcm? cipher;

    public long Length { get; private set; }
    /// <summary>The file could not take the data, a full disk for example. The rest is discarded.</summary>
    public bool Failed { get; private set; }
    public bool Spilled => file is not null;

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        if (sizeHint > ChunkBytes) throw new ArgumentOutOfRangeException(nameof(sizeHint));
        if (chunk is not null && filled == ChunkBytes) Retire();
        chunk ??= new byte[ChunkBytes];
        // A writer splits its bytes over whatever is left of the chunk.
        if (sizeHint > ChunkBytes - filled) throw new ArgumentOutOfRangeException(nameof(sizeHint));
        return chunk.AsMemory(filled);
    }

    public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, ChunkBytes - filled);
        filled += count;
        Length += count;
    }

    private void Retire()
    {
        if (!Failed)
        {
            try
            {
                if (file is null && (memory.Count + 1L) * ChunkBytes <= memoryLimit) memory.Add(chunk!);
                else
                {
                    if (file is null) Spill();
                    Seal(chunk!);
                }
            }
            catch (IOException)
            {
                Failed = true;
                memory.Clear();
            }
        }
        chunk = null;
        filled = 0;
    }

    private void Spill()
    {
        var path = Path.Combine(directory, "mx-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)));
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.Delete };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        file = new FileStream(path, options);
        File.Delete(path);
        cipher = new AesGcm(ProcessKey, TagBytes);
        foreach (var held in memory) Seal(held);
        memory.Clear();
    }

    private void Seal(byte[] plain)
    {
        var number = Interlocked.Increment(ref nonces);
        var output = new byte[ChunkBytes + TagBytes];
        cipher!.Encrypt(Nonce(number), plain, output.AsSpan(0, ChunkBytes), output.AsSpan(ChunkBytes));
        RandomAccess.Write(file!.SafeFileHandle, output, (long)sealedNonces.Count * output.Length);
        sealedNonces.Add(number);
    }

    private static byte[] Nonce(long number)
    {
        var nonce = new byte[12];
        BinaryPrimitives.WriteInt64BigEndian(nonce.AsSpan(4), number);
        return nonce;
    }

    /// <summary>A seekable view of what was written. Writing is over once it is opened.</summary>
    public Stream OpenRead() => new View(this);

    private byte[] Chunk(int index, byte[] scratch, byte[] plain)
    {
        var held = file is null ? memory.Count : sealedNonces.Count;
        if (index >= held) return chunk!;
        if (file is null) return memory[index];
        var read = 0;
        while (read < scratch.Length)
        {
            var count = RandomAccess.Read(file.SafeFileHandle, scratch.AsSpan(read), (long)index * scratch.Length + read);
            if (count == 0) throw new IOException("The buffered message is incomplete.");
            read += count;
        }
        cipher!.Decrypt(Nonce(sealedNonces[index]), scratch.AsSpan(0, ChunkBytes), scratch.AsSpan(ChunkBytes), plain);
        return plain;
    }

    public void Dispose()
    {
        file?.Dispose();
        cipher?.Dispose();
        memory.Clear();
        chunk = null;
    }

    private sealed class View(MessageBuffer buffer) : Stream
    {
        private byte[]? scratch, plain, current;
        private int loaded = -1;
        private long position;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => buffer.Length;
        public override long Position
        {
            get => position;
            set => position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
        }

        public override int Read(byte[] target, int offset, int count) => Read(target.AsSpan(offset, count));

        public override int Read(Span<byte> target)
        {
            if (position >= Length || target.IsEmpty) return 0;
            var index = (int)(position / ChunkBytes);
            var offset = (int)(position % ChunkBytes);
            if (index != loaded)
            {
                if (buffer.Spilled)
                {
                    scratch ??= new byte[ChunkBytes + TagBytes];
                    plain ??= new byte[ChunkBytes];
                }
                current = buffer.Chunk(index, scratch!, plain!);
                loaded = index;
            }
            var count = (int)Math.Min(Math.Min(target.Length, ChunkBytes - offset), Length - position);
            current.AsSpan(offset, count).CopyTo(target);
            position += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> target, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(target.Span));

        public override Task<int> ReadAsync(byte[] target, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(target.AsSpan(offset, count)));

        public override long Seek(long offset, SeekOrigin origin) => Position =
            offset + origin switch { SeekOrigin.Begin => 0, SeekOrigin.Current => position, _ => Length };

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] source, int offset, int count) => throw new NotSupportedException();
    }
}
