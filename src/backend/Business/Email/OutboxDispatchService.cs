using System.Diagnostics;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Business.Email;

// Operational results only; the database remains the source of truth for message status.
public enum DispatchCycleResult
{
    Idle, RetryRecorded, PermanentFailureRecorded, NotStarted, AcceptedRecorded,
    UncertainRecorded, RecoveryRequired
}

/// <summary>Trusted single-message dispatch. No scheduling or public entry point.</summary>
public sealed class OutboxDispatchService(OutboxWorkerLifecycle lifecycle,IEmailMimeComposer composer,
    IOutboxDkimSigner signer,IEmailTransport transport,DomainAdmissionPolicy policy,TimeProvider clock)
{
    public static readonly TimeSpan PreparationBudget=TimeSpan.FromSeconds(30);
    public static readonly TimeSpan HandoffBudget=TimeSpan.FromSeconds(60);
    public static readonly TimeSpan CompletionBudget=TimeSpan.FromSeconds(10);

    public async Task<DispatchCycleResult> RunOnceAsync(CancellationToken stoppingToken)
    {
        stoppingToken.ThrowIfCancellationRequested();
        OutboxLease? lease;
        using (var claim=CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
        {
            claim.CancelAfter(PreparationBudget);
            try { lease=await lifecycle.ClaimAsync(claim.Token); }
            catch (Exception) { return DispatchCycleResult.RecoveryRequired; }
        }
        if (lease is null) return DispatchCycleResult.Idle;

        SignedOutboundEmail? signed;
        using (var preparation=CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
        {
            preparation.CancelAfter(PreparationBudget);
            try
            {
                preparation.Token.ThrowIfCancellationRequested();
                var expected=OutboundEnvelope.TryCreate(lease,policy);
                var unsigned=expected is null?null:composer.Compose(lease,clock.GetUtcNow());
                if (expected is null || unsigned is null || !Matches(expected,unsigned.Envelope))
                    return await FinishAsync(lease,OutboxCompletion.PermanentFailure,DispatchCycleResult.PermanentFailureRecorded);
                signed=await signer.SignAsync(lease,unsigned,preparation.Token);
                preparation.Token.ThrowIfCancellationRequested();
                if (signed is not null && (!signed.Revision.Matches(lease.Fence) ||
                    !Matches(expected,signed.Email.Envelope))) signed=null;
            }
            catch (Exception) { signed=null; }
        }
        if (signed is null || stoppingToken.IsCancellationRequested)
            return await FinishAsync(lease,OutboxCompletion.Retry,DispatchCycleResult.RetryRecorded);

        // Start the monotonic budget BEFORE the database begin. It is shorter than the
        // renewed two-minute handoff lease; never intentionally start transport after it.
        var started=Stopwatch.GetTimestamp();
        using var handoff=CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        handoff.CancelAfter(HandoffBudget);
        Guid? feedbackToken;
        try
        {
            handoff.Token.ThrowIfCancellationRequested();
            feedbackToken=await lifecycle.BeginHandoffAsync(lease,signed.Revision,handoff.Token);
        }
        catch (Exception)
        {
            // The database may have committed even if the response was lost. Never send or
            // request a retry on ambiguous begin; expiry recovery decides from durable state.
            return DispatchCycleResult.RecoveryRequired;
        }
        if (feedbackToken is null)
        {
            // SQL may already have finalized authorization/suppression failure. Only an
            // exact still-leased token can record Retry. Never overwrite terminal state.
            return await FinishAsync(lease,OutboxCompletion.Retry,DispatchCycleResult.RetryRecorded,
                DispatchCycleResult.NotStarted);
        }

        var outcome=EmailTransportOutcome.Uncertain;
        try
        {
            if (!handoff.IsCancellationRequested && Stopwatch.GetElapsedTime(started)<HandoffBudget)
                outcome=await transport.SendAsync(signed.Email.WithFeedbackToken(feedbackToken.Value),handoff.Token);
        }
        catch (Exception) { /* after begin, every unknown outcome is uncertain */ }
        return outcome==EmailTransportOutcome.Accepted
            ? await FinishAsync(lease,OutboxCompletion.Accepted,DispatchCycleResult.AcceptedRecorded)
            : await FinishAsync(lease,OutboxCompletion.Uncertain,DispatchCycleResult.UncertainRecorded);
    }

    private async Task<DispatchCycleResult> FinishAsync(OutboxLease lease,OutboxCompletion completion,
        DispatchCycleResult success,DispatchCycleResult rejected=DispatchCycleResult.RecoveryRequired)
    {
        // Shutdown must not prevent a short best-effort completion write. No retry loop.
        using var deadline=new CancellationTokenSource(CompletionBudget);
        try { return await lifecycle.CompleteAsync(lease,completion,deadline.Token)?success:rejected; }
        catch (Exception) { return DispatchCycleResult.RecoveryRequired; }
    }

    private static bool Matches(OutboundEnvelope expected,OutboundEnvelope actual) =>
        expected.MessageId==actual.MessageId &&
        string.Equals(expected.From,actual.From,StringComparison.Ordinal) &&
        string.Equals(expected.InternetMessageId,actual.InternetMessageId,StringComparison.Ordinal) &&
        expected.Recipients.SequenceEqual(actual.Recipients,StringComparer.Ordinal);
}
