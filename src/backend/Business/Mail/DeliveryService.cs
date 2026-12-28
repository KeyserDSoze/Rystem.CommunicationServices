using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Mail;

// Operational results only; the database remains the source of truth for message status.
public enum DispatchCycleResult
{
    Idle, RetryRecorded, PermanentFailureRecorded, NotStarted, AcceptedRecorded,
    UncertainRecorded, RecoveryRequired
}

/// <summary>
/// One attempt of one delivery unit; no scheduling and no public entry point. The database is the source of truth:
/// a result that cannot be recorded is left to lease recovery, and nothing is ever sent twice from here.
/// </summary>
public sealed class DeliveryService(IDeliveryStore store, IEmailMimeComposer composer, IOutboxDkimSigner signer,
    IDeliveryTransport transport, DomainAdmissionPolicy policy, TimeProvider clock,
    ITransportCredentialProtector? protector = null, RelayDestinationRules? destinations = null, Func<double>? jitter = null,
    IDirectRouteStore? direct = null, DeliveryNode? node = null, IReadOnlyCollection<TransportKind>? claimed = null,
    ISubmittedContentReader? submitted = null, TimeSpan? handoffBudget = null, IContentStore? content = null,
    IContentScanner? scanner = null, DeliveryShares? shares = null, TimeSpan? roomBudget = null)
{
    public static readonly TimeSpan PreparationBudget = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan HandoffBudget = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan CompletionBudget = TimeSpan.FromSeconds(10);
    /// <summary>Direct delivery may try several hosts before the fence, and waits longer for their answers after it
    /// (RFC 5321 asks minutes). The first is shortened to what is left of the claim's lease, the second stays inside that
    /// of the handoff.</summary>
    public static readonly TimeSpan DirectFenceBudget = TimeSpan.FromSeconds(80);
    public static readonly TimeSpan DirectSessionBudget = TimeSpan.FromMinutes(6);
    /// <summary>How long the database holds a claim for a message with this many bytes of attachments.</summary>
    public static TimeSpan ClaimLease(long attachmentBytes) =>
        TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(attachmentBytes / 262144d);

    /// <summary>What a dispatcher that is not a delivery host claims.</summary>
    public static readonly IReadOnlyList<TransportKind> RelayKinds = [TransportKind.PlatformRelay, TransportKind.TenantRelay];
    private readonly RelayDestinationRules rules = destinations ?? new();
    private readonly Func<double> sample = jitter ?? Random.Shared.NextDouble;
    private readonly TimeSpan roomWait = roomBudget ?? TimeSpan.FromSeconds(30);
    // When the attempts in progress fill the spool, a unit is put back for this long.
    private static readonly TimeSpan RoomDelay = TimeSpan.FromSeconds(30);

    public async Task<DispatchCycleResult> RunOnceAsync(CancellationToken stoppingToken)
    {
        stoppingToken.ThrowIfCancellationRequested();
        DeliveryLease? lease;
        // Read before the claim: its lease starts later, so what is left of it is never overestimated.
        var claimedAt = clock.GetTimestamp();
        using (var claim = Linked(PreparationBudget, stoppingToken))
        {
            try
            {
                lease = shares is null ? await store.ClaimAsync(claimed ?? RelayKinds, claim.Token)
                    : await shares.ClaimAsync(store, claimed ?? RelayKinds, claim.Token);
            }
            catch (Exception) { return DispatchCycleResult.RecoveryRequired; }
        }
        if (lease is null) return DispatchCycleResult.Idle;
        try { return await DeliverAsync(lease, claimedAt, stoppingToken); }
        finally { shares?.Done(lease.Reference.TenantId); }
    }

    /// <summary>What is left of the claim's lease for what comes before the handoff, keeping the time to write back.</summary>
    private TimeSpan Left(DeliveryLease lease, long claimedAt) =>
        ClaimLease(lease.Attachments.Sum(x => x.Descriptor.Length)) - clock.GetElapsedTime(claimedAt) - CompletionBudget;

    /// <summary>A step before the handoff takes its budget, but no more than the claim has left.</summary>
    private TimeSpan Within(TimeSpan budget, DeliveryLease lease, long claimedAt)
    {
        var left = Left(lease, claimedAt);
        return left >= budget ? budget : left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    private TimeSpan FenceBudget(DeliveryLease lease) =>
        lease.Kind == TransportKind.Direct ? DirectFenceBudget : handoffBudget ?? HandoffBudget;

    /// <summary>Waiting left too little of the claim to try: the unit is to go back without an attempt counted.</summary>
    private bool OutOfTime(DeliveryLease lease, long claimedAt) => Left(lease, claimedAt) < FenceBudget(lease) / 2;

    private async Task<DispatchCycleResult> DeliverAsync(DeliveryLease lease, long claimedAt, CancellationToken stoppingToken)
    {
        if (lease.Attachments.Count == 0) return await SendAsync(lease, claimedAt, stoppingToken);
        // Room on disk for the files comes first: nothing of the attempt is used up while waiting for it.
        IDisposable? room;
        using (var waiting = Linked(Within(roomWait, lease, claimedAt), stoppingToken))
        {
            try { room = await composer.RoomAsync(lease.Attachments.Select(x => x.Descriptor).ToArray(), waiting.Token); }
            catch (Exception)
            {
                return await ReleaseAsync(lease, stoppingToken.IsCancellationRequested ? TimeSpan.Zero : RoomDelay);
            }
        }
        using (room) return await SendAsync(lease, claimedAt, stoppingToken);
    }

    private async Task<DispatchCycleResult> SendAsync(DeliveryLease lease, long claimedAt, CancellationToken stoppingToken)
    {
        if (lease.Kind != TransportKind.Direct) return await AttemptAsync(lease, claimedAt, null, stoppingToken);
        if (direct is null || node is null)
            return await FinishAsync(lease, lease.Ordinals, RecipientState.Deferred, "not_configured");

        DirectReservation? reservation;
        using (var reserving = Linked(Within(PreparationBudget, lease, claimedAt), stoppingToken))
        {
            try { reservation = await direct.ReserveAsync(lease.Reference, node, reserving.Token); }
            catch (Exception) { return DispatchCycleResult.RecoveryRequired; }
        }
        // Without an address the unit was given back to wait: nothing was attempted.
        if (reservation?.Route is not { } sending) return DispatchCycleResult.NotStarted;
        var session = new SessionReport();
        try { return await AttemptAsync(lease, claimedAt, sending, stoppingToken, session); }
        finally { await ReleaseAddressAsync(lease, session); }
    }

    private sealed class SessionReport
    {
        public TlsLevel? Tls { get; set; }
        public bool Throttled { get; set; }
    }

    // A reservation that cannot be released expires by itself.
    private async Task ReleaseAddressAsync(DeliveryLease lease, SessionReport session)
    {
        using var deadline = new CancellationTokenSource(CompletionBudget);
        try { await direct!.FinishAsync(lease.Reference, session.Tls, session.Throttled, deadline.Token); }
        catch (Exception) { }
    }

    private async Task<DispatchCycleResult> AttemptAsync(DeliveryLease lease, long claimedAt, DirectRoute? sending,
        CancellationToken stoppingToken, SessionReport? session = null)
    {
        DeliveryRoute route;
        RelayEndpoint? relay;
        string? returnPath = null;
        // A message with attachments is spooled; both are released when the attempt ends.
        using var emails = new Emails();
        var expected = OutboundEnvelope.TryCreate(lease.Message, policy);
        var files = expected is { Stored: false, Attachments.Count: > 0 };
        // Reading, scanning and signing large content takes what its size takes: a second more for each MiB.
        var allowed = PreparationBudget + TimeSpan.FromSeconds((expected?.Attachments.Sum(x => x.Length) ?? 0) / (1024 * 1024));
        using (var preparation = Linked(Within(allowed, lease, claimedAt), stoppingToken))
        {
            // A directly delivered message keeps the date of its acceptance at every attempt.
            var date = sending?.AcceptedAt ?? clock.GetUtcNow();
            try
            {
                emails.Unsigned = expected is null or { Stored: true } || files ? null
                    : composer.Compose(lease.Message, date);
            }
            catch (Exception) { }
            if (expected is null || !lease.Attachments.Select(x => x.Descriptor).SequenceEqual(expected.Attachments) ||
                !expected.Stored && !files && (emails.Unsigned is null || !expected.Matches(emails.Unsigned.Envelope)))
                return await FinishAsync(lease, lease.Ordinals, RecipientState.Failed, "permanent_failure");

            try
            {
                if (await store.RouteAsync(lease.Reference, preparation.Token) is not { } found)
                    return DispatchCycleResult.NotStarted;
                route = found;
            }
            catch (Exception) { return DispatchCycleResult.RecoveryRequired; }
            if (route.Status != TransportSelectionStatus.Selected)
                return await FinishAsync(lease, lease.Ordinals, RecipientState.Deferred,
                    route.Status == TransportSelectionStatus.NotAllowed ? "transport_not_allowed" : "not_configured");
            // The kind recorded on the message is never replaced, and a saved relay has no fallback.
            if (!TryOpen(lease, route, out relay))
                return await FinishAsync(lease, lease.Ordinals, RecipientState.Deferred, "credential_unavailable");
            // Direct delivery has its own return path.
            if (sending is null)
            {
                try { returnPath = await store.ReturnPathLabelAsync(lease.Reference, preparation.Token); }
                catch (Exception) { return DispatchCycleResult.RecoveryRequired; }
            }
            // Read after the route, which ends a message that may no longer be sent.
            if (expected.Stored)
            {
                SubmittedContent content;
                try
                {
                    content = submitted is null ? new(null) : await submitted.ReadAsync(lease.Reference, preparation.Token);
                    if (content.Mime is { } mime) emails.Unsigned = new OutboundEmail(expected, mime);
                }
                catch (Exception) { content = new(null); }
                if (emails.Unsigned is null)
                    return OutOfTime(lease, claimedAt) ? await ReleaseAsync(lease, RoomDelay)
                        : await FinishAsync(lease, lease.Ordinals, RecipientState.Deferred, content.Failure);
            }
            // Read after the route too: it costs a scan and the whole content.
            else if (files)
            {
                var (composed, state, reason) = await ComposeFilesAsync(lease, date, preparation.Token);
                if (composed is null)
                    return stoppingToken.IsCancellationRequested ? await ReleaseAsync(lease)
                        : state == RecipientState.Deferred && OutOfTime(lease, claimedAt)
                            ? await ReleaseAsync(lease, RoomDelay)
                        : await FinishAsync(lease, lease.Ordinals, state, reason);
                emails.Unsigned = composed;
                if (!expected.Matches(composed.Envelope))
                    return await FinishAsync(lease, lease.Ordinals, RecipientState.Failed, "permanent_failure");
            }

        }
        // A signer that signs one message at a time is waited for; a unit that does not get its turn was not attempted.
        ISigningTurn turn;
        using (var waiting = Linked(Within(roomWait, lease, claimedAt), stoppingToken))
        {
            try { turn = await signer.TurnAsync(waiting.Token); }
            catch (Exception)
            {
                return await ReleaseAsync(lease, stoppingToken.IsCancellationRequested ? TimeSpan.Zero : RoomDelay);
            }
        }
        // The signature has its own time, however long the wait for the turn was.
        using (turn)
        using (var signing = Linked(Within(allowed, lease, claimedAt), stoppingToken))
        {
            try
            {
                signing.Token.ThrowIfCancellationRequested();
                emails.Signed = await turn.SignAsync(lease.Message, emails.Unsigned!, signing.Token);
                signing.Token.ThrowIfCancellationRequested();
                if (emails.Signed is { } produced)
                {
                    if (!produced.Revision.Matches(lease.Message.Fence) || !expected.Matches(produced.Email.Envelope))
                        emails.Discard();
                    // The unsigned copy of a spooled message is not kept while it is sent.
                    else if (!ReferenceEquals(produced.Email, emails.Unsigned)) emails.Unsigned!.Dispose();
                }
            }
            catch (Exception) { emails.Discard(); }
        }
        // Nothing has left and nothing was attempted: the next worker takes it without losing an attempt.
        if (stoppingToken.IsCancellationRequested) return await ReleaseAsync(lease);
        if (OutOfTime(lease, claimedAt)) return await ReleaseAsync(lease, RoomDelay);
        if (emails.Signed is not { } signed)
            return await FinishAsync(lease, lease.Ordinals, RecipientState.Deferred, "signing_unavailable");

        var recipients = signed.Email.Envelope.Recipients;
        if (lease.Ordinals.Any(x => x > recipients.Count))
            return await FinishAsync(lease, lease.Ordinals, RecipientState.Failed, "permanent_failure");
        var current = signed;
        BegunHandoff? begun = null;
        var refused = false;
        var ambiguous = false;
        // The monotonic budget starts before the fence, ends within the lease of the claim and is shorter than the lease
        // the fence renews.
        var budget = FenceBudget(lease);
        var fence = Within(budget, lease, claimedAt);
        var started = clock.GetTimestamp();
        using var handoff = Linked(fence, stoppingToken);

        async Task<HandoffGrant?> BeginAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (clock.GetElapsedTime(started) >= fence || !IsEligible(lease, current.Revision))
            {
                refused = true;
                return null;
            }
            // The database may have committed even if the response was lost.
            ambiguous = true;
            begun = await store.BeginAsync(lease.Reference, current.Revision, route.Revision, ct);
            ambiguous = false;
            if (begun is null || begun.Ordinals.Count == 0 || begun.Ordinals.Any(x => x < 1 || x > recipients.Count))
            {
                refused = true;
                return null;
            }
            // The fence renewed the lease, which outlasts either budget and the recording of the result.
            if (sending is not null)
                handoff.CancelAfter(current.Email.Envelope.Attachments.Count == 0 ? DirectSessionBudget
                    : DirectSessionBudget + OutboundEmail.ExtraSendTime(current.Email.Length));
            else if (OutboundEmail.ExtraSendTime(current.Email.Length) is var extra && extra > TimeSpan.Zero)
                handoff.CancelAfter(budget + extra);
            // The session keeps its usual time: only the way to the fence was shortened.
            else if (fence < budget) handoff.CancelAfter(budget - clock.GetElapsedTime(started));
            return new(begun.FeedbackToken, begun.Ordinals.Select(x => recipients[x - 1]).ToArray());
        }

        DeliveryResult? result = null;
        try
        {
            result = await transport.DeliverAsync(new(signed.Email, relay,
                lease.Ordinals.Select(x => recipients[x - 1]).ToArray(), sending, returnPath), BeginAsync, handoff.Token);
        }
        catch (Exception) { }
        if (session is not null && result is not null)
        {
            session.Tls = result.Tls;
            session.Throttled = result.Throttled;
        }
        // Never send or ask for a retry on an ambiguous fence; lease recovery decides from the durable state.
        if (ambiguous) return DispatchCycleResult.RecoveryRequired;

        // Cut short by the end of the claim and not by the server: nothing left and nothing is to be counted.
        if (begun is null && fence < budget && clock.GetElapsedTime(started) >= fence &&
            (refused || result is null || result.Recipients.All(x => x.State == RecipientState.Deferred)))
            return await ReleaseAsync(lease, RoomDelay);

        var attempted = begun is not null && !refused ? begun.Ordinals : lease.Ordinals;
        if (refused)
            // The database may already have finished the unit; only a still-current lease records the retry.
            return await FinishAsync(lease, attempted, RecipientState.Deferred, "not_started", DispatchCycleResult.NotStarted);
        // Without an answer, only the fence says whether something may have left.
        var unknown = begun is null ? RecipientState.Deferred : RecipientState.Uncertain;
        var outcomes = attempted.Select(ordinal =>
        {
            var address = recipients[ordinal - 1];
            var found = result?.Recipients.FirstOrDefault(x => string.Equals(x.Address, address, StringComparison.Ordinal));
            var allowed = found is not null && (begun is not null ? found.State is RecipientState.Accepted
                    or RecipientState.Deferred or RecipientState.Rejected or RecipientState.Failed or RecipientState.Uncertain
                : found.State is RecipientState.Deferred or RecipientState.Rejected or RecipientState.Failed);
            return allowed ? new RecipientResult(ordinal, found!.State, found.Code, found.EnhancedStatus)
                : new RecipientResult(ordinal, unknown);
        }).ToArray();
        return await RecordAsync(lease, outcomes, result?.Reason ?? (result is null ? "connection_lost" : null),
            DispatchCycleResult.RecoveryRequired);
    }

    /// <summary>Scans what still owes a scan and writes the message from its stored content (001-FR-018).</summary>
    private async Task<(OutboundEmail? Email, RecipientState State, string Reason)> ComposeFilesAsync(DeliveryLease lease,
        DateTimeOffset date, CancellationToken ct)
    {
        (OutboundEmail?, RecipientState, string) Waits(string reason) => (null, RecipientState.Deferred, reason);
        // Found infected once is found infected: whatever a new scan would say, the message never leaves.
        if (lease.Attachments.Any(x => x.Infected)) return (null, RecipientState.Failed, "attachment_rejected");
        if (content is null) return Waits("content_unavailable");
        var scanning = false;
        try
        {
            foreach (var file in lease.Attachments.Where(x => x.ScanPending))
            {
                var outcome = ContentScanOutcome.Unavailable;
                if (scanner is not null)
                    await using (var stored = await content.OpenReadAsync(file.Content, 0, ct))
                    {
                        scanning = true;
                        outcome = await scanner.ScanAsync(stored, ct);
                        scanning = false;
                    }
                if (outcome == ContentScanOutcome.Unavailable) return Waits("scanner_unavailable");
                var infected = outcome == ContentScanOutcome.Infected;
                await store.RecordScanAsync(lease.Reference, file.UploadId, infected, ct);
                if (infected) return (null, RecipientState.Failed, "attachment_rejected");
            }
            var email = await composer.ComposeAsync(lease.Message, date, lease.Attachments
                .Select(x => new AttachmentContent(x.Descriptor, token => content.OpenReadAsync(x.Content, 0, token)))
                .ToArray(), ct);
            return email is null ? (null, RecipientState.Failed, "permanent_failure") : (email, default, "");
        }
        catch (ContentIntegrityException) { return Waits("content_unreadable"); }
        catch (ContentUnavailableException) { return Waits("content_unavailable"); }
        // A scan that outlasts the preparation. Otherwise the store, the disk of the spool or the time: none of them says
        // anything about the message.
        catch (Exception) { return Waits(scanning ? "scanner_unavailable" : "content_unavailable"); }
    }

    private sealed class Emails : IDisposable
    {
        public OutboundEmail? Unsigned { get; set; }
        public SignedOutboundEmail? Signed { get; set; }

        public void Discard()
        {
            Signed?.Email.Dispose();
            Signed = null;
        }

        public void Dispose()
        {
            Discard();
            Unsigned?.Dispose();
        }
    }

    private bool IsEligible(DeliveryLease lease, DkimHandoffRevision revision) =>
        lease.Reference.TenantId == lease.Message.Fence.TenantId && revision.Matches(lease.Message.Fence) &&
        ApiKeySendAuthorizationService.IsEligible(lease.Message.Fence, policy);

    private bool TryOpen(DeliveryLease lease, DeliveryRoute route, out RelayEndpoint? relay)
    {
        relay = null;
        if (route.Relay is not { } saved) return lease.Kind is TransportKind.PlatformRelay or TransportKind.Direct;
        if (protector is null) return false;
        var tenant = lease.Kind == TransportKind.TenantRelay;
        var settings = saved.Relay;
        try
        {
            var password = protector.Unprotect(new(tenant ? lease.Reference.TenantId : RelayCredentialContext.Platform,
                saved.CredentialRevision, settings.Host, settings.Port, settings.Tls, settings.Username), saved.Credential);
            relay = new(settings.Host, settings.Port, settings.Tls, settings.Username, password,
                tenant ? rules.AllowPrivateTenantRelay : rules.AllowPrivatePlatformRelay);
            return true;
        }
        catch (Exception) { return false; }
    }

    private static CancellationTokenSource Linked(TimeSpan budget, CancellationToken stoppingToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        source.CancelAfter(budget);
        return source;
    }

    private Task<DispatchCycleResult> FinishAsync(DeliveryLease lease, IReadOnlyList<int> ordinals, RecipientState state,
        string reason, DispatchCycleResult rejected = DispatchCycleResult.RecoveryRequired) =>
        RecordAsync(lease, ordinals.Select(x => new RecipientResult(x, state)).ToArray(), reason, rejected);

    private async Task<DispatchCycleResult> RecordAsync(DeliveryLease lease, RecipientResult[] outcomes, string? reason,
        DispatchCycleResult rejected)
    {
        var states = outcomes.Select(x => x.State).ToArray();
        var success = states.Contains(RecipientState.Deferred) ? DispatchCycleResult.RetryRecorded
            : states.Contains(RecipientState.Uncertain) ? DispatchCycleResult.UncertainRecorded
            : states.Contains(RecipientState.Accepted) ? DispatchCycleResult.AcceptedRecorded
            : DispatchCycleResult.PermanentFailureRecorded;
        // Shutdown must not prevent a short best-effort completion write. No retry loop.
        using var deadline = new CancellationTokenSource(CompletionBudget);
        try
        {
            return await store.CompleteAsync(lease.Reference, outcomes, reason,
                RetrySchedule.Delay(Math.Max(1, lease.Attempts), sample()), deadline.Token) ? success : rejected;
        }
        catch (Exception) { return DispatchCycleResult.RecoveryRequired; }
    }

    private async Task<DispatchCycleResult> ReleaseAsync(DeliveryLease lease, TimeSpan delay = default)
    {
        using var deadline = new CancellationTokenSource(CompletionBudget);
        try
        {
            return await store.ReleaseAsync(lease.Reference, delay, deadline.Token)
                ? DispatchCycleResult.NotStarted : DispatchCycleResult.RecoveryRequired;
        }
        catch (Exception) { return DispatchCycleResult.RecoveryRequired; }
    }
}
