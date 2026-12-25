using Rystem.CommunicationServices.Domains.Mail.Imap;

namespace Rystem.CommunicationServices.MailHost.Imap;

/// <summary>The octets of one connection. A read, once started, is never cancelled: cancelling one would end the TLS
/// stream, and a session waits for input and for other things at once.</summary>
internal sealed class ImapConnection(Stream stream)
{
    private readonly byte[] input = new byte[16 * 1024];
    private readonly byte[] output = new byte[64 * 1024];
    private int start, end, pendingOutput;
    private Task<int>? reading;

    public ReadOnlySpan<byte> Buffered => input.AsSpan(start, end - start);
    public void Consume(int count) => start += count;
    /// <summary>Whether a read has room, or one is under way already.</summary>
    public bool CanRead => reading is not null || end - start < input.Length;

    /// <summary>The read in progress, started when there is none.</summary>
    public Task<int> ReadAsync()
    {
        if (reading is not null) return reading;
        if (start > 0)
        {
            input.AsSpan(start, end - start).CopyTo(input);
            (start, end) = (0, end - start);
        }
        return reading = stream.ReadAsync(input.AsMemory(end)).AsTask();
    }

    /// <summary>Takes over a finished read; false when the client closed.</summary>
    public async Task<bool> CompleteReadAsync()
    {
        var count = await reading!;
        reading = null;
        end += count;
        return count > 0;
    }

    /// <summary>A read that is left behind must not surface as an unobserved failure.</summary>
    public void Abandon() => _ = reading?.ContinueWith(x => x.Exception, TaskContinuationOptions.OnlyOnFaulted);

    /// <summary>Output is gathered and written when it grows or at a flush; every write has a deadline.</summary>
    public async Task WriteAsync(ReadOnlyMemory<byte> data, TimeSpan timeout, CancellationToken abort)
    {
        while (!data.IsEmpty)
        {
            var count = Math.Min(data.Length, output.Length - pendingOutput);
            data.Span[..count].CopyTo(output.AsSpan(pendingOutput));
            pendingOutput += count;
            data = data[count..];
            if (pendingOutput == output.Length) await FlushAsync(timeout, abort);
        }
    }

    public async Task FlushAsync(TimeSpan timeout, CancellationToken abort)
    {
        if (pendingOutput == 0) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(abort);
        deadline.CancelAfter(timeout);
        var count = pendingOutput;
        pendingOutput = 0;
        await stream.WriteAsync(output.AsMemory(0, count), deadline.Token);
        await stream.FlushAsync(deadline.Token);
    }

    /// <summary>Drops what was not yet written.</summary>
    public void Discard() => pendingOutput = 0;
}
