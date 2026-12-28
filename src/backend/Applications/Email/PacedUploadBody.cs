using System.Diagnostics;

namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>The body of an upload with a lowest rate. Only the time spent waiting for the caller counts, so a slow store
/// or scanner costs it nothing, and bytes sent ahead buy at most the patience of silence.</summary>
public sealed class PacedUploadBody(Stream source, UploadPace pace) : Stream
{
    private TimeSpan allowance = pace.Patience;

    public bool TooSlow { get; private set; }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (TooSlow) throw Slow();
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        waiting.CancelAfter(allowance);
        var started = Stopwatch.GetTimestamp();
        int count;
        try { count = await source.ReadAsync(buffer, waiting.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && waiting.IsCancellationRequested)
        {
            throw Slow();
        }
        if (count == 0) return 0;
        allowance += TimeSpan.FromSeconds((double)count / pace.BytesPerSecond) - Stopwatch.GetElapsedTime(started);
        if (allowance > pace.Patience) allowance = pace.Patience;
        return allowance > TimeSpan.Zero ? count : throw Slow();
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    private IOException Slow()
    {
        TooSlow = true;
        return new IOException("The file arrives too slowly.");
    }
}
