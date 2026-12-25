namespace Rystem.CommunicationServices.Business.Mail.Inbound;

/// <summary>The bytes that are stored: what this server adds, then the received message without the ranges it takes
/// out. Nothing is copied; the received message stays where it is.</summary>
public sealed class DeliveredMessage : Stream
{
    private readonly Stream source;
    private readonly byte[] added;
    // Where each kept range of the source begins here, and where it is there.
    private readonly List<(long At, long Source, long Length)> ranges = [];
    private long position;

    public override long Length { get; }

    /// <param name="removed">Ranges of the source to leave out, in order and apart.</param>
    public DeliveredMessage(byte[] added, Stream source, IEnumerable<(long Offset, long Length)> removed)
    {
        this.added = added;
        this.source = source;
        long at = added.Length, from = 0;
        foreach (var (offset, length) in removed.Append((source.Length, 0)))
        {
            if (offset > from) ranges.Add((at, from, offset - from));
            at += Math.Max(0, offset - from);
            from = offset + length;
        }
        Length = at;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Position
    {
        get => position;
        set => position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (position >= Length || buffer.IsEmpty) return 0;
        if (position < added.Length)
        {
            var own = (int)Math.Min(buffer.Length, added.Length - position);
            added.AsSpan((int)position, own).CopyTo(buffer);
            position += own;
            return own;
        }
        var range = ranges.Last(x => x.At <= position);
        var into = position - range.At;
        source.Position = range.Source + into;
        var read = source.Read(buffer[..(int)Math.Min(buffer.Length, range.Length - into)]);
        position += read;
        return read;
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Read(buffer.Span));

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        Task.FromResult(Read(buffer.AsSpan(offset, count)));

    public override long Seek(long offset, SeekOrigin origin) => Position =
        offset + origin switch { SeekOrigin.Begin => 0, SeekOrigin.Current => position, _ => Length };

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
