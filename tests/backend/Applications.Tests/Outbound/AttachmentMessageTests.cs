using System.Security.Cryptography;
using System.Text;
using MimeKit;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Outbound;

/// <summary>A message with attachments as it is written, signed and offered to a relay (001-FR-008, FR-014).</summary>
public sealed class AttachmentMessageTests : IDisposable
{
    private readonly AttachmentMessages lab = new();
    private static CancellationToken Ct => CancellationToken.None;
    private static readonly DateTimeOffset Date = new(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);

    public void Dispose() => lab.Dispose();

    private static byte[] Bytes(OutboundEmail email)
    {
        using var stream = email.Open();
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    [Theory]
    [InlineData(1, 3 * 1024 * 1024)]
    [InlineData(20, 1)]
    public async Task The_room_reserved_for_a_message_holds_it_written_and_signed(int count, int length)
    {
        var files = new List<DeliveryAttachment>();
        for (var index = 0; index < count; index++)
            files.Add(await lab.StoreAsync($"file {index} \u00e8 {new string('x', 200)}.bin", "application/octet-stream",
                RandomNumberGenerator.GetBytes(length)));
        var lease = lab.Lease(files);

        using var unsigned = (await lab.Composer.ComposeAsync(lease, Date, lab.Sources(files), Ct))!;

        // The signed copy adds its signature, and the spool the tag of every chunk of 64 KiB it encrypts.
        var signed = unsigned.Length + 4096;
        Assert.InRange(2 * (signed + (signed / 65536 + 1) * 16), 1,
            MimeKitEmailComposer.RoomFor(files.Select(x => x.Descriptor).ToArray()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("<p>Body text</p>")]
    public async Task The_attachments_follow_the_body_in_their_order_with_their_declared_names_and_types(string? html)
    {
        var first = RandomNumberGenerator.GetBytes(200_000);
        var second = Encoding.UTF8.GetBytes("Subject: not a message\r\nFrom: x@y.test\r\n\r\nplain text\r\n");
        DeliveryAttachment[] files =
        [
            await lab.StoreAsync("report 2026.pdf", "application/pdf", first),
            await lab.StoreAsync("note.txt", "text/plain", second),
            await lab.StoreAsync("headers", "text/rfc822-headers", second)
        ];
        var lease = lab.Lease(files, html);

        using var email = (await lab.Composer.ComposeAsync(lease, Date, lab.Sources(files), Ct))!;

        Assert.Equal(files.Select(x => x.Descriptor), email.Envelope.Attachments);
        var wire = Bytes(email);
        Assert.Equal(email.Length, wire.Length);
        using var message = MimeMessage.Load(new MemoryStream(wire));
        var mixed = Assert.IsType<Multipart>(message.Body);
        Assert.True(mixed.ContentType.IsMimeType("multipart", "mixed"));
        Assert.Equal(4, mixed.Count);
        if (html is null) Assert.Equal("Body text", Assert.IsType<TextPart>(mixed[0]).Text);
        else Assert.True(mixed[0].ContentType.IsMimeType("multipart", "alternative"));
        var parts = mixed.Skip(1).Cast<MimePart>().ToArray();
        Assert.Equal(["report 2026.pdf", "note.txt", "headers"], parts.Select(x => x.ContentDisposition!.FileName));
        Assert.Equal(["application/pdf", "text/plain", "text/rfc822-headers"], parts.Select(x => x.ContentType.MimeType));
        Assert.All(parts, x =>
        {
            Assert.Equal("attachment", x.ContentDisposition!.Disposition);
            Assert.Equal(ContentEncoding.Base64, x.ContentTransferEncoding);
            Assert.Empty(x.ContentType.Parameters);
        });
        foreach (var (part, content) in parts.Zip([first, second, second]))
        {
            using var decoded = new MemoryStream();
            part.Content!.DecodeTo(decoded);
            Assert.Equal(content, decoded.ToArray());
        }
        // Seven bit, short lines, and the same bytes after parsing.
        Assert.DoesNotContain(wire, x => x > 126);
        Assert.All(Encoding.ASCII.GetString(wire).Split("\r\n"), x => Assert.True(x.Length <= 998));
        using var again = new MemoryStream();
        message.WriteTo(StoredFormat(), again);
        Assert.Equal(wire, again.ToArray());
        Assert.Null(lab.Composer.Compose(lease, Date));
    }

    private static FormatOptions StoredFormat()
    {
        var format = FormatOptions.Default.Clone();
        format.NewLineFormat = NewLineFormat.Dos;
        format.EnsureNewLine = true;
        return format;
    }

    // MimeKit's own parameter encoding splits characters and reads encoded words inside quotes.
    [Theory]
    [InlineData("Fattura è lunga lunga lunga lunga lunga lunga lunga lunga lunga lunga lunga \"1\".pdf")]
    [InlineData("=?utf-8?b?aGVsbG8=?=.pdf")]
    [InlineData("a =?x?q?y?= b;c%20'd'*.txt")]
    [InlineData("two  spaces.txt")]
    [InlineData("😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀😀")]
    public async Task A_name_arrives_exactly_as_it_was_given(string name)
    {
        DeliveryAttachment[] files = [await lab.StoreAsync(name, "application/octet-stream", new byte[] { 1, 2, 3 })];

        using var email = (await lab.Composer.ComposeAsync(lab.Lease(files), Date, lab.Sources(files), Ct))!;

        var wire = Bytes(email);
        Assert.DoesNotContain(wire, x => x > 126);
        using var message = MimeMessage.Load(new MemoryStream(wire));
        var part = (MimePart)((Multipart)message.Body!)[1];
        Assert.Equal(name.Normalize(), part.FileName);
        Assert.Single(part.ContentDisposition!.Parameters);
    }

    [Fact]
    public async Task Only_the_attachments_that_were_accepted_are_composed()
    {
        var one = await lab.StoreAsync("a.bin", "application/octet-stream", new byte[] { 1 });
        var other = await lab.StoreAsync("b.bin", "application/octet-stream", new byte[] { 2 });
        var lease = lab.Lease(new[] { one, other });

        Assert.Null(await lab.Composer.ComposeAsync(lease, Date, lab.Sources([one]), Ct));
        Assert.Null(await lab.Composer.ComposeAsync(lease, Date, lab.Sources([other, one]), Ct));
        Assert.Null(await lab.Composer.ComposeAsync(lease, Date, [], Ct));
        Assert.Null(await new MimeKitEmailComposer(lab.Policy).ComposeAsync(lease, Date, lab.Sources([one, other]), Ct));
        // A name that was erased leaves nothing to compose from.
        var erased = lease with
        {
            Submission = lease.Submission.WithAttachments(lease.Submission.Attachments
                .Select(x => x with { Descriptor = null }).ToArray())!
        };
        Assert.Null(OutboundEnvelope.TryCreate(erased, lab.Policy));
    }

    [Fact]
    public async Task A_relay_is_offered_the_signed_message_byte_for_byte()
    {
        var content = RandomNumberGenerator.GetBytes(3 * 1024 * 1024);
        DeliveryAttachment[] files =
        [
            await lab.StoreAsync("data.bin", "application/octet-stream", content),
            await lab.StoreAsync("città.txt", "text/plain", "uno\ndue\r\n.tre\n"u8.ToArray())
        ];
        using var email = await lab.SignedAsync(files, "<p>Body</p>");
        await using var peer = new FakeSmtpPeer();

        var result = await Deliver(email, peer);

        Assert.All(result.Recipients, x => Assert.Equal(RecipientState.Accepted, x.State));
        var delivered = Assert.Single(peer.Messages);
        Assert.Equal(Bytes(email), delivered);
        var attached = lab.Verify(new MemoryStream(delivered));
        Assert.Equal(files.Select(x => (x.Descriptor.FileName, x.Descriptor.MediaType, x.Descriptor.Length, x.Descriptor.Sha256)), attached);
    }

    [Fact]
    public async Task A_relay_that_takes_less_is_not_sent_the_message()
    {
        DeliveryAttachment[] files = [await lab.StoreAsync("data.bin", "application/octet-stream", new byte[200_000])];
        using var email = await lab.SignedAsync(files);
        await using var peer = new FakeSmtpPeer { Size = 100_000 };

        var result = await Deliver(email, peer, () => Assert.Fail("The fence must not be taken."));

        Assert.False(result.HandedOff);
        Assert.Equal("message_too_large", result.Reason);
        Assert.All(result.Recipients, x => Assert.Equal((RecipientState.Rejected, 552, "5.3.4"),
            (x.State, x.Code, x.EnhancedStatus)));
        Assert.DoesNotContain(peer.Commands, x => x.StartsWith("MAIL", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("content")]
    [InlineData("name")]
    [InlineData("type")]
    [InlineData("extra")]
    public async Task A_message_whose_attachments_are_not_the_accepted_ones_never_leaves(string change)
    {
        var content = RandomNumberGenerator.GetBytes(1000);
        var file = await lab.StoreAsync("data.bin", "application/octet-stream", content);
        var lease = lab.Lease(new[] { file });
        var other = change == "content" ? RandomNumberGenerator.GetBytes(1000) : content;
        var sent = await lab.StoreAsync(change == "name" ? "other.bin" : "data.bin",
            change == "type" ? "application/pdf" : "application/octet-stream", other);
        DeliveryAttachment[] composed = change == "extra" ? [file, sent] : [sent];
        var composedLease = lab.Lease(composed) with { Reference = lease.Reference, Fence = lease.Fence };
        composedLease = composedLease with
        {
            Submission = EmailSubmissionOf(composedLease, lease)
        };
        using var unsigned = (await lab.Composer.ComposeAsync(composedLease, Date, lab.Sources(composed), Ct))!;
        using var signed = (await lab.Signer.SignAsync(composedLease, unsigned, Ct))!.Email;
        using var forged = new OutboundEmail(OutboundEnvelope.TryCreate(lease, lab.Policy)!, new Borrowed(signed));
        await using var peer = new FakeSmtpPeer();

        var result = await Deliver(forged, peer, () => Assert.Fail("The fence must not be taken."));

        Assert.Equal("invalid_message", result.Reason);
        Assert.Equal(0, peer.Connections);
    }

    private static Domains.Email.EmailSubmission EmailSubmissionOf(OutboxLease composed, OutboxLease accepted) =>
        Domains.Email.EmailSubmission.TryCreate(accepted.Fence.SenderId, accepted.Submission.From, AttachmentMessages.To,
            accepted.Submission.Subject, accepted.Submission.TextBody, accepted.Submission.IdempotencyKey)!
            .WithAttachments(composed.Submission.Attachments)!;

    private sealed class Borrowed(OutboundEmail email) : IOutboundMime
    {
        public long Length => email.Length;
        public Stream Open() => email.Open();
        public void Dispose() { }
    }

    private static async Task<DeliveryResult> Deliver(OutboundEmail email, FakeSmtpPeer peer, Action? fenced = null)
    {
        var transport = new MailKitEmailTransport(new SmtpRelayOptions("localhost", peer.Port, SmtpRelayTls.StartTls),
            trust: peer.Trust);
        return await transport.DeliverAsync(new(email, null, AttachmentMessages.To), _ =>
        {
            fenced?.Invoke();
            return Task.FromResult<HandoffGrant?>(new(Guid.NewGuid(), AttachmentMessages.To));
        }, Ct);
    }
}
