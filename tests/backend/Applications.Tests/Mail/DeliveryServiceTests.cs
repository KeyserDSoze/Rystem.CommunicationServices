using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class DeliveryServiceTests
{
    [Fact]
    public async Task Confirmed_fence_sends_the_signed_message_and_records_each_recipient()
    {
        var f = new Fixture();
        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await f.Run());
        Assert.Equal(new[] { "claim", "compose", "route", "sign", "deliver", "begin", "complete" }, f.Events);
        Assert.Equal(f.Signed!.Email.CopyMime(), f.Request!.Email.CopyMime());
        Assert.Null(f.Request.Relay);
        Assert.Equal(f.Signed.Revision, f.BegunRevision);
        Assert.Equal(f.Token, f.Grant!.FeedbackToken);
        Assert.Equal(new[] { 1, 2 }, f.Completed!.Select(x => x.Ordinal));
        Assert.All(f.Completed!, x => Assert.Equal(RecipientState.Accepted, x.State));
    }

    [Fact]
    public async Task Idle_has_no_side_effects()
    {
        var f = new Fixture { Empty = true };
        Assert.Equal(DispatchCycleResult.Idle, await f.Run());
        Assert.Equal(new[] { "claim" }, f.Events);
        Assert.Equal(new[] { TransportKind.PlatformRelay, TransportKind.TenantRelay }, f.Kinds);
    }

    [Theory]
    [InlineData("compose-null", RecipientState.Failed, "permanent_failure", DispatchCycleResult.PermanentFailureRecorded)]
    [InlineData("compose-foreign", RecipientState.Failed, "permanent_failure", DispatchCycleResult.PermanentFailureRecorded)]
    [InlineData("route-not-allowed", RecipientState.Deferred, "transport_not_allowed", DispatchCycleResult.RetryRecorded)]
    [InlineData("route-not-configured", RecipientState.Deferred, "not_configured", DispatchCycleResult.RetryRecorded)]
    [InlineData("sign-null", RecipientState.Deferred, "signing_unavailable", DispatchCycleResult.RetryRecorded)]
    [InlineData("sign-throws", RecipientState.Deferred, "signing_unavailable", DispatchCycleResult.RetryRecorded)]
    [InlineData("sign-foreign", RecipientState.Deferred, "signing_unavailable", DispatchCycleResult.RetryRecorded)]
    [InlineData("revision-foreign", RecipientState.Deferred, "signing_unavailable", DispatchCycleResult.RetryRecorded)]
    public async Task Preparation_failures_never_reach_the_transport(string fault, RecipientState state, string reason,
        DispatchCycleResult expected)
    {
        var f = new Fixture { Fault = fault };
        Assert.Equal(expected, await f.Run());
        Assert.Equal("complete", f.Events[^1]);
        Assert.DoesNotContain("deliver", f.Events);
        Assert.Equal(reason, f.Reason);
        Assert.All(f.Completed!, x => Assert.Equal(state, x.State));
    }

    [Fact]
    public async Task Retry_delay_follows_the_attempt_number()
    {
        var f = new Fixture { Fault = "sign-null", Attempts = 3 };
        await f.Run();
        Assert.Equal(TimeSpan.FromMinutes(15), f.RetryAfter);
    }

    [Theory]
    [InlineData(true, DispatchCycleResult.RetryRecorded)]
    [InlineData(false, DispatchCycleResult.NotStarted)]
    public async Task Refused_fence_records_a_retry_only_while_the_lease_still_holds(bool complete, DispatchCycleResult expected)
    {
        var f = new Fixture { Fault = "begin-denied", Complete = complete };
        Assert.Equal(expected, await f.Run());
        Assert.Equal("not_started", f.Reason);
        Assert.All(f.Completed!, x => Assert.Equal(RecipientState.Deferred, x.State));
    }

    [Fact]
    public async Task Ambiguous_fence_leaves_recovery_without_recording_anything()
    {
        var f = new Fixture { Fault = "begin-throws" };
        Assert.Equal(DispatchCycleResult.RecoveryRequired, await f.Run());
        Assert.Null(f.Completed);
    }

    [Theory]
    [InlineData("deliver-throws", DispatchCycleResult.RetryRecorded, RecipientState.Deferred)]
    [InlineData("deliver-throws-after-fence", DispatchCycleResult.UncertainRecorded, RecipientState.Uncertain)]
    [InlineData("deliver-partial", DispatchCycleResult.UncertainRecorded, RecipientState.Uncertain)]
    public async Task Unexpected_transport_failure_is_uncertain_only_after_the_fence(string fault,
        DispatchCycleResult expected, RecipientState state)
    {
        var f = new Fixture { Fault = fault };
        Assert.Equal(expected, await f.Run());
        Assert.Equal(new[] { 1, 2 }, f.Completed!.Select(x => x.Ordinal));
        Assert.Equal(state, f.Completed![1].State);
    }

    [Fact]
    public async Task Shutdown_before_the_fence_releases_the_attempt()
    {
        using var cancellation = new CancellationTokenSource();
        var f = new Fixture { CancelAfterSigning = cancellation };
        Assert.Equal(DispatchCycleResult.NotStarted, await f.Run(cancellation.Token));
        Assert.Equal(new[] { "claim", "compose", "route", "sign", "release" }, f.Events);
    }

    [Theory]
    [InlineData("completion-throws")]
    [InlineData("completion-denied")]
    public async Task Completion_failure_never_sends_again(string fault)
    {
        var f = new Fixture { Fault = fault };
        Assert.Equal(DispatchCycleResult.RecoveryRequired, await f.Run());
        Assert.Single(f.Events, x => x == "deliver");
        Assert.Equal("complete", f.Events[^1]);
    }

    [Fact]
    public void Only_a_message_larger_than_a_composed_one_is_given_more_time_and_never_more_than_its_lease()
    {
        Assert.Equal(TimeSpan.Zero, OutboundEmail.ExtraSendTime(1));
        Assert.Equal(TimeSpan.Zero, OutboundEmail.ExtraSendTime(OutboundEmail.MaximumMimeBytes));
        // Ten MiB at 64 KiB a second, beyond what a composed message may be.
        Assert.Equal(TimeSpan.FromSeconds(161),
            OutboundEmail.ExtraSendTime(OutboundEmail.MaximumMimeBytes + 161 * 64 * 1024));
        var largest = OutboundEmail.ExtraSendTime(OutboundEmail.MaximumStoredMimeBytes);
        Assert.InRange(largest, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(3));
        // The fence renews the lease for seven minutes: the send and the recording of its result stay inside.
        Assert.True(DeliveryService.HandoffBudget + largest + DeliveryService.CompletionBudget < TimeSpan.FromMinutes(6));
    }

    [Theory]
    [InlineData(1000, DispatchCycleResult.UncertainRecorded, RecipientState.Uncertain)]
    [InlineData(512 * 1024, DispatchCycleResult.AcceptedRecorded, RecipientState.Accepted)]
    public async Task After_the_fence_a_large_message_has_the_time_its_size_takes(int bytes, DispatchCycleResult expected,
        RecipientState state)
    {
        var f = new Fixture { StoredBytes = bytes, Budget = TimeSpan.FromSeconds(1), Upload = TimeSpan.FromSeconds(3) };
        Assert.Equal(expected, await f.Run());
        Assert.All(f.Completed!, x => Assert.Equal(state, x.State));
    }

    [Fact]
    public async Task Before_the_fence_a_large_message_has_no_more_time_than_any_other()
    {
        var f = new Fixture { StoredBytes = 512 * 1024, Budget = TimeSpan.FromSeconds(1), Connecting = TimeSpan.FromSeconds(2) };
        await f.Run();
        Assert.DoesNotContain("begin", f.Events);
        Assert.Equal("not_started", f.Reason);
    }

    private sealed class Fixture : IDeliveryStore, IEmailMimeComposer, IOutboxDkimSigner, IDeliveryTransport,
        ISubmittedContentReader
    {
        private bool stored;
        private int storedBytes;
        /// <summary>The message is the stored MIME of a mail client, of this size.</summary>
        public int StoredBytes
        {
            get => storedBytes;
            init
            {
                (storedBytes, stored) = (value, true);
                var fence = message!.Fence with { Mailbox = true, KeyId = Guid.Empty };
                message = message with
                {
                    Fence = fence,
                    Submission = EmailSubmission.TryCreateStored(fence.SenderId, fence.Address,
                        ["first@example.org", "second@example.net"], [], [], "dispatch", new byte[32])!
                };
            }
        }
        public TimeSpan? Budget { get; init; }
        public TimeSpan Connecting { get; init; }
        public TimeSpan Upload { get; init; }
        private readonly DomainAdmissionPolicy policy = new(allowTestDomains: true);
        private OutboxLease message;
        private DeliveryLease lease = null!;
        public List<string> Events { get; } = [];
        public string? Fault { get; init; }
        public bool Empty { get; init; }
        public bool Complete { get; init; } = true;
        public int Attempts { get; init; } = 1;
        public CancellationTokenSource? CancelAfterSigning { get; init; }
        public SignedOutboundEmail? Signed { get; private set; }
        public DeliveryRequest? Request { get; private set; }
        public HandoffGrant? Grant { get; private set; }
        public DkimHandoffRevision? BegunRevision { get; private set; }
        public IReadOnlyList<RecipientResult>? Completed { get; private set; }
        public IReadOnlyCollection<TransportKind>? Kinds { get; private set; }
        public string? Reason { get; private set; }
        public TimeSpan RetryAfter { get; private set; }
        public Guid Token { get; } = Guid.NewGuid();

        public Fixture()
        {
            var tenant = Guid.NewGuid();
            var sender = Guid.NewGuid();
            var fence = new ApiKeySendFence(tenant, Guid.NewGuid(), sender, Guid.NewGuid(), "sender@mail.test", "mail.test",
                0, 0, 0, null, null);
            var submission = EmailSubmission.TryCreate(sender, fence.Address, ["first@example.org", "second@example.net"],
                "Subject", "Body", "dispatch")!;
            message = new(new(tenant, Guid.NewGuid(), Guid.NewGuid()), DateTimeOffset.UtcNow.AddMinutes(2), 1, fence, submission);
        }

        public Task<DispatchCycleResult> Run(CancellationToken ct = default) =>
            new DeliveryService(this, this, this, this, policy, TimeProvider.System, jitter: () => 0.5, submitted: this,
                handoffBudget: Budget).RunOnceAsync(ct);

        public Task<SubmittedContent> ReadAsync(DeliveryReference reference, CancellationToken ct) =>
            Task.FromResult(new SubmittedContent(new byte[storedBytes]));

        public Task<DeliveryLease?> ClaimAsync(IReadOnlyCollection<TransportKind> kinds, CancellationToken ct)
        {
            Events.Add("claim");
            Kinds = kinds;
            var reference = new DeliveryReference(message.Reference.TenantId, message.Reference.MessageId, Guid.NewGuid(),
                message.Reference.LeaseId);
            lease = new(reference, TransportKind.PlatformRelay, Attempts, [1, 2], message);
            return Task.FromResult<DeliveryLease?>(Empty ? null : lease);
        }

        public OutboundEmail? Compose(OutboxLease value, DateTimeOffset date)
        {
            Events.Add("compose");
            Assert.Same(message, value);
            return Fault == "compose-null" ? null : new(Envelope(Fault == "compose-foreign"), [1]);
        }

        public Task<DeliveryRoute?> RouteAsync(DeliveryReference reference, CancellationToken ct)
        {
            Events.Add("route");
            Assert.Equal(lease.Reference, reference);
            return Task.FromResult<DeliveryRoute?>(new(Fault == "route-not-allowed" ? TransportSelectionStatus.NotAllowed
                : Fault == "route-not-configured" ? TransportSelectionStatus.NotConfigured : TransportSelectionStatus.Selected, 4));
        }

        public Task<SignedOutboundEmail?> SignAsync(OutboxLease value, OutboundEmail unsigned, CancellationToken ct)
        {
            Events.Add("sign");
            if (Fault == "sign-throws") throw new InvalidOperationException();
            if (Fault == "sign-null") return Task.FromResult<SignedOutboundEmail?>(null);
            var revision = new DkimHandoffRevision(Fault == "revision-foreign" ? Guid.NewGuid() : message.Fence.TenantId,
                message.Fence.DomainId, Guid.NewGuid(), 0, 1);
            Signed = new(Fault == "sign-foreign" ? new(Envelope(true), [2])
                : unsigned.WithSignedMime(stored ? unsigned.CopyMime() : [2]), revision);
            CancelAfterSigning?.Cancel();
            return Task.FromResult<SignedOutboundEmail?>(Signed);
        }

        public async Task<DeliveryResult> DeliverAsync(DeliveryRequest request,
            Func<CancellationToken, Task<HandoffGrant?>> beginHandoff, CancellationToken ct)
        {
            Events.Add("deliver");
            Request = request;
            if (Fault == "deliver-throws") throw new InvalidOperationException();
            // A transport that does not watch the time while it connects.
            await Task.Delay(Connecting, CancellationToken.None);
            Grant = await beginHandoff(Connecting > TimeSpan.Zero ? CancellationToken.None : ct);
            if (Grant is null) return new(false, [], "not_started");
            if (Fault == "deliver-throws-after-fence") throw new InvalidOperationException();
            await Task.Delay(Upload, ct);
            var recipients = Grant.Recipients.Select(x => new RecipientOutcome(x, RecipientState.Accepted, 250)).ToArray();
            // A result that leaves a recipient out says nothing about it.
            return new(true, Fault == "deliver-partial" ? recipients[..1] : recipients);
        }

        public Task<string?> ReturnPathLabelAsync(DeliveryReference reference, CancellationToken ct) =>
            Task.FromResult<string?>(null);

        public Task<BegunHandoff?> BeginAsync(DeliveryReference reference, DkimHandoffRevision revision, long routeRevision,
            CancellationToken ct)
        {
            Events.Add("begin");
            Assert.Equal(lease.Reference, reference);
            Assert.Equal(4, routeRevision);
            BegunRevision = revision;
            if (Fault == "begin-throws") throw new InvalidOperationException();
            return Task.FromResult<BegunHandoff?>(Fault == "begin-denied" ? null : new(Token, [1, 2]));
        }

        public Task<bool> CompleteAsync(DeliveryReference reference, IReadOnlyList<RecipientResult> recipients, string? reason,
            TimeSpan retryAfter, CancellationToken ct)
        {
            Events.Add("complete");
            Assert.Equal(lease.Reference, reference);
            Assert.True(ct.CanBeCanceled);
            Assert.False(ct.IsCancellationRequested);
            (Completed, Reason, RetryAfter) = (recipients, reason, retryAfter);
            if (Fault == "completion-throws") throw new InvalidOperationException();
            return Task.FromResult(Complete && Fault != "completion-denied");
        }

        public Task<bool> ReleaseAsync(DeliveryReference reference, TimeSpan delay, CancellationToken ct)
        {
            Events.Add("release");
            Assert.Equal(lease.Reference, reference);
            return Task.FromResult(true);
        }

        private OutboundEnvelope Envelope(bool foreign) => OutboundEnvelope.TryCreate(foreign
            ? message with { Reference = message.Reference with { MessageId = Guid.NewGuid() } } : message, policy)!;
    }
}
