using System.Security.Cryptography;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Tests.Outbound;
using Xunit;
using Xunit.Abstractions;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Runs alone, because it measures the memory of the whole process.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class MemoryCollection
{
    public const string Name = "memory";
}

/// <summary>The largest message there is, sent without keeping it in memory (001-FR-015, SC-006).</summary>
[Collection(MemoryCollection.Name)]
public sealed class LargeMessageDispatchTests(ITestOutputHelper output) : IDisposable
{
    private readonly AttachmentMessages lab = new();

    public void Dispose() => lab.Dispose();

    [Fact]
    public async Task Twenty_attachments_of_fifty_MiB_together_are_sent_in_a_fraction_of_that_memory()
    {
        const int files = AttachmentPolicy.CeilingAttachments;
        var length = AttachmentPolicy.CeilingBytes / files;
        var attachments = new DeliveryAttachment[files];
        for (var i = 0; i < files; i++)
        {
            var block = RandomNumberGenerator.GetBytes(1024 * 1024);
            using var content = new Repeated(block, length);
            attachments[i] = await lab.StoreAsync($"part {i:00}.bin", "application/octet-stream", content, scanPending: true);
        }
        Assert.Equal(AttachmentPolicy.CeilingBytes, attachments.Sum(x => x.Descriptor.Length));
        var received = Path.Combine(lab.Root, "received.eml");
        await using var peer = new FakeSmtpPeer { SaveTo = received };
        var store = new ScriptedStore(lab, attachments);
        var transport = new MailKitEmailTransport(new SmtpRelayOptions("localhost", peer.Port, SmtpRelayTls.StartTls),
            trust: peer.Trust);
        var service = new DeliveryService(store, lab.Composer, lab.Signer, transport, lab.Policy, TimeProvider.System,
            content: lab.Content, scanner: new Sink());

        DispatchCycleResult result;
        long peak;
        int samples;
        using (var memory = new Watch())
        {
            result = await service.RunOnceAsync(CancellationToken.None);
            peak = memory.Peak;
            samples = memory.Samples;
        }

        Assert.Equal(DispatchCycleResult.AcceptedRecorded, result);
        var wire = new FileInfo(received).Length;
        output.WriteLine($"Message of {wire} bytes; live managed memory grew by at most {peak} bytes ({samples} samples).");
        Assert.InRange(wire, 70_000_000, Business.Email.OutboundEmail.MaximumAttachmentMimeBytes);
        Assert.True(peak < 64 * 1024 * 1024, $"Live managed memory grew by {peak} bytes.");
        if (Environment.GetEnvironmentVariable("DKIM_FIXTURE_DIR") is { } directory) lab.WriteFixture(received, directory);
        using var message = File.OpenRead(received);
        var attached = lab.Verify(message);
        Assert.Equal(attachments.Select(x => (x.Descriptor.FileName, x.Descriptor.MediaType, x.Descriptor.Length,
            x.Descriptor.Sha256)), attached);
    }

    // The largest live set seen while something runs; every sample collects first.
    private sealed class Watch : IDisposable
    {
        private readonly long baseline = GC.GetTotalMemory(forceFullCollection: true);
        private readonly Thread thread;
        private volatile bool stopping;
        private long peak;
        private int samples;

        public int Samples => samples;

        public Watch()
        {
            thread = new Thread(() =>
            {
                while (!stopping)
                {
                    Sample();
                    Thread.Sleep(5);
                }
            });
            thread.Start();
        }

        public long Peak
        {
            get
            {
                Sample();
                return Interlocked.Read(ref peak);
            }
        }

        private void Sample()
        {
            Interlocked.Increment(ref samples);
            var grown = GC.GetTotalMemory(forceFullCollection: true) - baseline;
            long seen;
            while (grown > (seen = Interlocked.Read(ref peak)) && Interlocked.CompareExchange(ref peak, grown, seen) != seen) { }
        }

        public void Dispose()
        {
            stopping = true;
            thread.Join();
        }
    }

    private sealed class Sink : IContentScanner
    {
        public async Task<ContentScanOutcome> ScanAsync(Stream content, CancellationToken ct)
        {
            await content.CopyToAsync(Stream.Null, ct);
            return ContentScanOutcome.Clean;
        }

        public Task<bool> PingAsync(CancellationToken ct) => Task.FromResult(true);
    }

    // A content of any length from one block.
    private sealed class Repeated(byte[] block, long length) : Stream
    {
        private long position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var at = (int)(position % block.Length);
            var taken = (int)Math.Min(Math.Min(count, block.Length - at), length - position);
            block.AsSpan(at, taken).CopyTo(buffer.AsSpan(offset));
            position += taken;
            return taken;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
