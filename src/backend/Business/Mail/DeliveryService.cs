using System.Diagnostics;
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
    ISubmittedContentReader? submitted = null, TimeSpan? handoffBudget = null)
{
    public static readonly TimeSpan PreparationBudget = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan HandoffBudget = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan CompletionBudget = TimeSpan.FromSeconds(10);
    /// <summary>Direct delivery may try several hosts before the fence, and waits longer for their answers after it
    /// (RFC 5321 asks minutes). Both stay inside the leases of the claim and of the handoff.</summary>
    public static readonly TimeSpan DirectFenceBudget = TimeSpan.FromSeconds(80);
    public static readonly TimeSpan DirectSessionBudget = TimeSpan.FromMinutes(6);
    /// <summary>What a dispatcher that is not a delivery host claims.</summary>
    public static readonly IReadOnlyList<TransportKind> RelayKinds = [TransportKind.PlatformRelay, TransportKind.TenantRelay];
    private readonly RelayDestinationRules rules = destinations ?? new();
    private readonly Func<double> sample = jitter ?? Random.Shared.NextDouble;

    public async Task<DispatchCycleResult> RunOnceAsync(CancellationToken stoppingToken)
    {
        stoppingToken.ThrowIfCancellationRequested();
        DeliveryLease? lease;
        using (var claim = Linked(PreparationBudget, stoppingToken))
        {
            try { lease = await store.ClaimAsync(claimed ?? RelayKinds, claim.Token); }
            catch (Exception) { return DispatchCycleResult.RecoveryRequired; }
        }
        if (lease is null) return DispatchCycleResult.Idle;
        if (lease.Kind != TransportKind.Direct) return await AttemptAsync(lease, null, stoppingToken);
        if (direct is null || node is null)
            return await FinishAsync(lease, lease.Ordinals, RecipientState.Deferred, "not_configured");

        DirectReservation? reservation;
        using (var reserving = Linked(PreparationBudget, stoppingToken))
        {
            try { reservation = await direct.ReserveAsync(lease.Reference, node, reserving.Token); }
            catch (Exception) { return DispatchCycleResult.RecoveryRequired; }
        }
        // Without an address the unit was given back to wait: nothing was attempted.
        if (reservation?.Route is not { } sending) return DispatchCycleResult.NotStarted;
        var session = new SessionReport();
        try { return await AttemptAsync(lease, sending, stoppingToken, session); }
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

    private async Task<DispatchCycleResult> AttemptAsync(DeliveryLease lease, DirectRoute? sending,
        CancellationToken stoppingToken, SessionReport? session = null)
    {
        DeliveryRoute route;
        RelayEndpoint? relay;
        string? returnPath = null;
        SignedOutboundEmail? signed = null;
        using (var preparation = Linked(PreparationBudget, stoppingToken))
        {
            var expected = OutboundEnvelope.TryCreate(lease.Message, policy);
            OutboundEmail? unsigned = null;
            // A directly delivered message keeps the date of its acceptance at every attempt.
            try
            {
                unsigned = expected is null or { Stored: true } ? null
                    : composer.Compose(lease.Message, sending?.AcceptedAt ?? clock.GetUtcNow());
            }
            catch (Exception) { }
            if (expected is null || !expected.Stored && (unsigned is null || !expected.Matches(unsigned.Envelope)))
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
                    if (content.Mime is { } mime) unsigned = new OutboundEmail(expected, mime);
                }
                catch (Exception) { content = new(null); }
                if (unsigned is null)
                    return await FinishAsync(lease, lease.Ordinals, RecipientState.Deferred, content.Failure);
            }

            try
            {
                preparation.Token.ThrowIfCancellationRequested();
                signed = await signer.SignAsync(lease.Message, unsigned!, preparation.Token);
                preparation.Token.ThrowIfCancellationRequested();
                if (signed is not null && (!signed.Revision.Matches(lease.Message.Fence) ||
                    !expected.Matches(signed.Email.Envelope))) signed = null;
            }
            catch (Exception) { signed = null; }
        }
        // Nothing has left and nothing was attempted: the next worker takes it without losing an attempt.
        if (stoppingToken.IsCancellationRequested) return await ReleaseAsync(lease);
        if (signed is null) return await FinishAsync(lease, lease.Ordinals, RecipientState.Deferred, "signing_unavailable");

        var recipients = signed.Email.Envelope.Recipients;
        if (lease.Ordinals.Any(x => x > recipients.Count))
            return await FinishAsync(lease, lease.Ordinals, RecipientState.Failed, "permanent_failure");
        var current = signed;
        BegunHandoff? begun = null;
        var refused = false;
        var ambiguous = false;
        // The monotonic budget starts before the fence and is shorter than the lease it renews.
        var started = Stopwatch.GetTimestamp();
        var budget = sending is null ? handoffBudget ?? HandoffBudget : DirectFenceBudget;
        using var handoff = Linked(budget, stoppingToken);

        async Task<HandoffGrant?> BeginAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (Stopwatch.GetElapsedTime(started) >= budget || !IsEligible(lease, current.Revision))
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
            // The fence renewed the lease for seven minutes, which outlasts either budget and the recording of the result.
            if (sending is not null) handoff.CancelAfter(DirectSessionBudget);
            else if (OutboundEmail.ExtraSendTime(current.Email.Length) is var extra && extra > TimeSpan.Zero)
                handoff.CancelAfter(budget + extra);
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

    private async Task<DispatchCycleResult> ReleaseAsync(DeliveryLease lease)
    {
        using var deadline = new CancellationTokenSource(CompletionBudget);
        try
        {
            return await store.ReleaseAsync(lease.Reference, TimeSpan.Zero, deadline.Token)
                ? DispatchCycleResult.NotStarted : DispatchCycleResult.RecoveryRequired;
        }
        catch (Exception) { return DispatchCycleResult.RecoveryRequired; }
    }
}
