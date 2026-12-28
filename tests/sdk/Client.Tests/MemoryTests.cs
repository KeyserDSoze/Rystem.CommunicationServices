using System.Net;
using Xunit;

namespace Rystem.CommunicationServices.Client.Tests;

/// <summary>Measures the memory of the whole process, so nothing else runs meanwhile.</summary>
[CollectionDefinition("Memory", DisableParallelization = true)]
public sealed class MemoryCollection;

[Collection("Memory")]
public sealed class MemoryTests
{
    private const int Mebibyte = 1024 * 1024;

    [Fact]
    public async Task Fifty_mebibytes_of_attachments_are_sent_without_being_held()
    {
        var handler = new Draining();
        using var client = new HttpClient(handler);
        var sender = new RystemEmailClient(client, new RystemClientOptions { BaseAddress = FakeServer.Address, ApiKey = FakeServer.Key });
        var message = new EmailMessage
        {
            SenderId = Guid.NewGuid(), From = "a@example.org", To = ["b@example.org"], Subject = "s", TextBody = "t",
            Attachments = Enumerable.Range(0, 5)
                .Select(x => EmailAttachment.FromStream($"{x}.bin", () => new Generated(10 * Mebibyte, (byte)x))).ToArray()
        };

        handler.Baseline = GC.GetTotalMemory(forceFullCollection: true);
        await sender.SendAsync(message);

        Assert.Equal(50L * Mebibyte, handler.Received);
        // 010-SC-004.
        Assert.InRange(handler.Peak, long.MinValue, 16 * Mebibyte);
    }

    /// <summary>Reads each upload as it is written and looks at the live memory every mebibyte.</summary>
    private sealed class Draining : HttpMessageHandler
    {
        private long received, peak;
        public long Baseline { get; set; }
        public long Received => received;
        public long Peak => peak;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath != "/api/email/uploads")
                return new(HttpStatusCode.Accepted)
                {
                    Content = new StringContent("""{"messageId":"33333333-3333-4333-8333-333333333333","duplicate":false}""")
                };
            await request.Content!.CopyToAsync(new Sink(this), ct);
            return new(HttpStatusCode.Created)
            {
                Content = new StringContent($$"""
                    {"uploadId":"{{Guid.NewGuid()}}","state":"ready","length":1,"sha256":"00","scan":"clean",
                     "expiresAt":"2026-12-29T10:00:00Z","duplicate":false}
                    """)
            };
        }

        private sealed class Sink(Draining owner) : Stream
        {
            private long next = Mebibyte;

            private void Count(int count)
            {
                var total = Interlocked.Add(ref owner.received, count);
                if (total < next) return;
                next = total + Mebibyte;
                var live = GC.GetTotalMemory(forceFullCollection: true) - owner.Baseline;
                if (live > owner.peak) owner.peak = live;
            }

            public override void Write(byte[] buffer, int offset, int count) => Count(count);
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
            {
                Count(buffer.Length);
                return default;
            }
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }

    /// <summary>A file that exists only while it is read.</summary>
    private sealed class Generated(long length, byte seed) : Stream
    {
        private long position;

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var count = (int)Math.Min(buffer.Length, length - position);
            for (var i = 0; i < count; i++) buffer[i] = (byte)(seed + position + i);
            position += count;
            return count;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => new(Read(buffer.Span));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
