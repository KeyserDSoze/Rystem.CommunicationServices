using System.Security.Cryptography;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Tests.Outbound;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>The dispatch of a message with attachments: scan where it is still owed, read, sign, send (001-FR-017,
/// FR-018). The database side is scripted; content, spool, signature and SMTP session are real.</summary>
public sealed class AttachmentDispatchTests : IDisposable
{
    private readonly AttachmentMessages lab = new();
    private static CancellationToken Ct => CancellationToken.None;

    public void Dispose() => lab.Dispose();

    [Fact]
    public async Task The_message_is_read_signed_and_sent_and_its_spool_is_released()
    {
        var content = RandomNumberGenerator.GetBytes(500_000);
        DeliveryAttachment[] files = [await lab.StoreAsync("data.bin", "application/octet-stream", content)];
        var store = new ScriptedStore(lab, files);
        var scanner = new Scanner(ContentScanOutcome.Clean);
        await using var peer = new FakeSmtpPeer();

        var result = await Run(store, peer, scanner);

        Assert.Equal(DispatchCycleResult.AcceptedRecorded, result);
        Assert.Equal(0, scanner.Scans);
        var attached = Assert.Single(lab.Verify(new MemoryStream(Assert.Single(peer.Messages))));
        Assert.Equal(("data.bin", "application/octet-stream", 500_000L, files[0].Descriptor.Sha256), attached);
        Assert.Throws<ObjectDisposedException>(() => store.Delivered!.Email.Open());
    }

    [Fact]
    public async Task An_attachment_that_still_owes_a_scan_is_scanned_before_it_leaves()
    {
        var content = RandomNumberGenerator.GetBytes(10_000);
        DeliveryAttachment[] files =
        [
            await lab.StoreAsync("clean.bin", "application/octet-stream", new byte[5]),
            await lab.StoreAsync("data.bin", "application/octet-stream", content, scanPending: true)
        ];
        var store = new ScriptedStore(lab, files);
        var scanner = new Scanner(ContentScanOutcome.Clean);
        await using var peer = new FakeSmtpPeer();

        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await Run(store, peer, scanner));

        Assert.Equal(1, scanner.Scans);
        Assert.Equal(content, scanner.Seen);
        Assert.Equal((files[1].UploadId, false), Assert.Single(store.Scans));
        Assert.Single(peer.Messages);
    }

    [Theory]
    [InlineData(ContentScanOutcome.Infected, DispatchCycleResult.PermanentFailureRecorded, RecipientState.Failed, "attachment_rejected")]
    [InlineData(ContentScanOutcome.Unavailable, DispatchCycleResult.RetryRecorded, RecipientState.Deferred, "scanner_unavailable")]
    public async Task Content_that_is_not_known_to_be_clean_never_leaves(ContentScanOutcome outcome, DispatchCycleResult expected,
        RecipientState state, string reason)
    {
        DeliveryAttachment[] files = [await lab.StoreAsync("data.bin", "application/octet-stream", new byte[5], scanPending: true)];
        var store = new ScriptedStore(lab, files);
        await using var peer = new FakeSmtpPeer();

        Assert.Equal(expected, await Run(store, peer, new Scanner(outcome)));

        Assert.Equal(reason, store.Reason);
        Assert.All(store.Completed!, x => Assert.Equal(state, x.State));
        Assert.Equal(0, peer.Connections);
        if (outcome == ContentScanOutcome.Infected) Assert.Equal((files[0].UploadId, true), Assert.Single(store.Scans));
        else Assert.Empty(store.Scans);
    }

    [Theory]
    [InlineData("missing", "content_unreadable")]
    [InlineData("altered", "content_unreadable")]
    [InlineData("unreachable", "content_unavailable")]
    [InlineData("no-storage", "content_unavailable")]
    [InlineData("no-scanner", "scanner_unavailable")]
    // The disk of the temporary files is full or gone.
    [InlineData("no-spool", "content_unavailable")]
    public async Task Content_that_cannot_be_read_waits(string fault, string reason)
    {
        DeliveryAttachment[] files =
        [
            await lab.StoreAsync("data.bin", "application/octet-stream", new byte[100_000], scanPending: fault == "no-scanner")
        ];
        if (fault == "missing") await lab.Content.DeleteAsync(files[0].Content.Key, Ct);
        if (fault == "altered")
        {
            var path = Assert.Single(Directory.GetFiles(Path.Combine(lab.Root, "content"), "*", SearchOption.AllDirectories));
            var bytes = File.ReadAllBytes(path);
            bytes[^1] ^= 1;
            File.WriteAllBytes(path, bytes);
        }
        if (fault == "no-spool")
        {
            var spool = Path.Combine(lab.Root, "spool");
            Directory.Delete(spool, recursive: true);
            File.WriteAllText(spool, "nothing can be written here");
        }
        var store = new ScriptedStore(lab, files);
        await using var peer = new FakeSmtpPeer();

        var content = fault == "no-storage" ? null : fault == "unreachable" ? new Unreachable() : lab.Content;
        Assert.Equal(DispatchCycleResult.RetryRecorded,
            await Run(store, peer, fault == "no-scanner" ? null : new Scanner(ContentScanOutcome.Clean), content));

        Assert.Equal(reason, store.Reason);
        Assert.Equal(0, peer.Connections);
    }

    [Fact]
    public async Task A_scan_that_takes_longer_than_the_preparation_is_the_scanner_being_unavailable()
    {
        DeliveryAttachment[] files = [await lab.StoreAsync("data.bin", "application/octet-stream", new byte[5], scanPending: true)];
        var store = new ScriptedStore(lab, files);
        await using var peer = new FakeSmtpPeer();

        Assert.Equal(DispatchCycleResult.RetryRecorded, await Run(store, peer, new Stuck()));

        Assert.Equal("scanner_unavailable", store.Reason);
        Assert.Equal(0, peer.Connections);
    }

    [Fact]
    public async Task A_lease_whose_attachments_are_not_those_of_the_message_is_never_sent()
    {
        DeliveryAttachment[] files = [await lab.StoreAsync("data.bin", "application/octet-stream", new byte[5])];
        var other = await lab.StoreAsync("data.bin", "application/octet-stream", new byte[6]);
        var store = new ScriptedStore(lab, files) { Attachments = [other] };
        await using var peer = new FakeSmtpPeer();

        Assert.Equal(DispatchCycleResult.PermanentFailureRecorded, await Run(store, peer, new Scanner(ContentScanOutcome.Clean)));

        Assert.Equal("permanent_failure", store.Reason);
        Assert.Equal(0, peer.Connections);
    }

    private Task<DispatchCycleResult> Run(ScriptedStore store, FakeSmtpPeer peer, IContentScanner? scanner) =>
        Run(store, peer, scanner, lab.Content);

    private Task<DispatchCycleResult> Run(ScriptedStore store, FakeSmtpPeer peer, IContentScanner? scanner, IContentStore? content)
    {
        var transport = new Recording(new MailKitEmailTransport(
            new SmtpRelayOptions("localhost", peer.Port, SmtpRelayTls.StartTls), trust: peer.Trust), store);
        return new DeliveryService(store, lab.Composer, lab.Signer, transport, lab.Policy, TimeProvider.System,
            jitter: () => 0.5, content: content, scanner: scanner).RunOnceAsync(Ct);
    }

    private sealed class Recording(IDeliveryTransport inner, ScriptedStore store) : IDeliveryTransport
    {
        public Task<DeliveryResult> DeliverAsync(DeliveryRequest request,
            Func<CancellationToken, Task<HandoffGrant?>> beginHandoff, CancellationToken ct)
        {
            store.Delivered = request;
            return inner.DeliverAsync(request, beginHandoff, ct);
        }
    }

    private sealed class Scanner(ContentScanOutcome outcome) : IContentScanner
    {
        public int Scans { get; private set; }
        public byte[]? Seen { get; private set; }

        public async Task<ContentScanOutcome> ScanAsync(Stream content, CancellationToken ct)
        {
            Scans++;
            using var copy = new MemoryStream();
            await content.CopyToAsync(copy, ct);
            Seen = copy.ToArray();
            return outcome;
        }

        public Task<bool> PingAsync(CancellationToken ct) => Task.FromResult(true);
    }

    // Cancelled by the preparation budget, as a scanner that does not answer in time is.
    private sealed class Stuck : IContentScanner
    {
        public Task<ContentScanOutcome> ScanAsync(Stream content, CancellationToken ct) =>
            throw new OperationCanceledException();
        public Task<bool> PingAsync(CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class Unreachable : IContentStore
    {
        public Task<ContentReference> PutAsync(ContentKey key, Stream content, long maximumLength, CancellationToken ct) =>
            throw new ContentUnavailableException();
        public Task<Stream> OpenReadAsync(ContentReference reference, long offset, CancellationToken ct) =>
            throw new ContentUnavailableException();
        public Task DeleteAsync(ContentKey key, CancellationToken ct) => throw new ContentUnavailableException();
    }
}

/// <summary>One unit of a claimed message with attachments, without a database.</summary>
internal sealed class ScriptedStore(AttachmentMessages lab, IReadOnlyList<DeliveryAttachment> accepted) : IDeliveryStore
{
    private readonly OutboxLease message = lab.Lease(accepted);
    private DeliveryReference? reference;

    public IReadOnlyList<DeliveryAttachment> Attachments { get; init; } = accepted;
    public List<(Guid UploadId, bool Infected)> Scans { get; } = [];
    public DeliveryRequest? Delivered { get; set; }
    public IReadOnlyList<RecipientResult>? Completed { get; private set; }
    public string? Reason { get; private set; }

    public Task<DeliveryLease?> ClaimAsync(IReadOnlyCollection<TransportKind> kinds, CancellationToken ct)
    {
        reference = new(message.Reference.TenantId, message.Reference.MessageId, Guid.NewGuid(), message.Reference.LeaseId);
        return Task.FromResult<DeliveryLease?>(new(reference, TransportKind.PlatformRelay, 1, [1, 2], message)
        {
            Attachments = Attachments
        });
    }

    public Task<bool> RecordScanAsync(DeliveryReference unit, Guid uploadId, bool infected, CancellationToken ct)
    {
        Assert.Equal(reference, unit);
        Scans.Add((uploadId, infected));
        return Task.FromResult(true);
    }

    public Task<DeliveryRoute?> RouteAsync(DeliveryReference unit, CancellationToken ct) =>
        Task.FromResult<DeliveryRoute?>(new(TransportSelectionStatus.Selected, 1));
    public Task<string?> ReturnPathLabelAsync(DeliveryReference unit, CancellationToken ct) => Task.FromResult<string?>(null);
    public Task<BegunHandoff?> BeginAsync(DeliveryReference unit, DkimHandoffRevision revision, long routeRevision,
        CancellationToken ct) => Task.FromResult<BegunHandoff?>(new(Guid.NewGuid(), [1, 2]));

    public Task<bool> CompleteAsync(DeliveryReference unit, IReadOnlyList<RecipientResult> recipients, string? reason,
        TimeSpan retryAfter, CancellationToken ct)
    {
        (Completed, Reason) = (recipients, reason);
        return Task.FromResult(true);
    }

    public Task<bool> ReleaseAsync(DeliveryReference unit, TimeSpan delay, CancellationToken ct) => Task.FromResult(true);
}
