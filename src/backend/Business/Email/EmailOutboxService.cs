using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Email;

public enum OutboxEnqueueStatus { Denied, Enqueued, Duplicate, Conflict, Throttled, CapacityExceeded, RecipientSuppressed, TransportNotConfigured, SenderDomainNotReady, RecipientUnsubscribed, UnsubscribeUnavailable, SubscriptionInactive, ServiceArchived, SendingRefused, ContentRejected, ContentUnchecked }
public sealed record OutboxEnqueueResult(OutboxEnqueueStatus Status, Guid? MessageId = null,
    SendingRefusal? Refusal = null);

public interface IEmailOutboxStore
{
    Task<OutboxEnqueueResult> EnqueueAsync(ApiKeySendFence fence, EmailSubmission submission, CancellationToken ct);

    /// <summary>What a repeat of an accepted request is answered, without storing anything.</summary>
    /// <returns>Null when this request was not seen.</returns>
    Task<OutboxEnqueueResult?> ReplayAsync(ApiKeySendFence fence, EmailSubmission submission, CancellationToken ct);

    /// <returns>Null when the key or the sender no longer exists.</returns>
    Task<SendingPrecheck?> PrecheckAsync(ApiKeySendFence fence, int recipients, CancellationToken ct);

    /// <summary>Counts a message the content filter refused.</summary>
    Task ContentRefusedAsync(ApiKeySendFence fence, CancellationToken ct);
}

// This is the only submission path; do not reserve quota separately before calling it.
public sealed class EmailOutboxService(IEmailOutboxStore store, DomainAdmissionPolicy policy,
    IHostedUnsubscribeLinks? links = null, OutgoingContentCheck? content = null)
{
    public async Task<OutboxEnqueueResult> EnqueueAsync(ApiKeySendFence fence, EmailSubmission submission, CancellationToken ct)
    {
        if (fence is null || submission is null || !ApiKeySendAuthorizationService.IsEligible(fence,policy) ||
            fence.SenderId!=submission.SenderId || !string.Equals(fence.Address,submission.From,StringComparison.Ordinal))
            return new(OutboxEnqueueStatus.Denied);
        // What was accepted once is not judged again.
        if (content is not null && await store.ReplayAsync(fence,submission,ct) is { } replay) return replay;
        // A replay issues nothing: the link of a duplicate is simply never stored. Without a public address the
        // store still answers a replay, and refuses a new message.
        if (submission.Unsubscribe?.Mode==UnsubscribeMode.Hosted && links is not null &&
            await links.CreateAsync(ct) is { } link) submission=submission.WithUnsubscribeLink(link);
        if (content is not null)
        {
            if (await store.PrecheckAsync(fence,submission.EnvelopeRecipients.Count,ct) is not { } allowed)
                return new(OutboxEnqueueStatus.Denied);
            if (allowed.Refusal is { } refusal) return new(OutboxEnqueueStatus.SendingRefused,Refusal: refusal);
            var judged = await content.JudgeAsync(fence.TenantId,submission,allowed.SenderName,ct);
            switch (judged.Decision)
            {
                case ContentDecision.Rejected:
                    await store.ContentRefusedAsync(fence,ct);
                    return new(OutboxEnqueueStatus.ContentRejected);
                case ContentDecision.Unavailable:
                    return new(OutboxEnqueueStatus.ContentUnchecked);
            }
            submission = judged.Submission;
        }
        return await store.EnqueueAsync(fence,submission,ct);
    }
}
