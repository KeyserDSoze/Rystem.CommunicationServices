using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Business.Email;

public enum OutboxEnqueueStatus { Denied, Enqueued, Duplicate, Conflict, Throttled, CapacityExceeded, RecipientSuppressed, TransportNotConfigured, SenderDomainNotReady, RecipientUnsubscribed, UnsubscribeUnavailable, SubscriptionInactive, ServiceArchived, SendingRefused }
public sealed record OutboxEnqueueResult(OutboxEnqueueStatus Status, Guid? MessageId = null,
    SendingRefusal? Refusal = null);

public interface IEmailOutboxStore
{
    Task<OutboxEnqueueResult> EnqueueAsync(ApiKeySendFence fence, EmailSubmission submission, CancellationToken ct);
}

// This is the only submission path; do not reserve quota separately before calling it.
public sealed class EmailOutboxService(IEmailOutboxStore store, DomainAdmissionPolicy policy,
    IHostedUnsubscribeLinks? links = null)
{
    public async Task<OutboxEnqueueResult> EnqueueAsync(ApiKeySendFence fence, EmailSubmission submission, CancellationToken ct)
    {
        if (fence is null || submission is null || !ApiKeySendAuthorizationService.IsEligible(fence,policy) ||
            fence.SenderId!=submission.SenderId || !string.Equals(fence.Address,submission.From,StringComparison.Ordinal))
            return new(OutboxEnqueueStatus.Denied);
        // A replay issues nothing: the link of a duplicate is simply never stored. Without a public address the
        // store still answers a replay, and refuses a new message.
        if (submission.Unsubscribe?.Mode==UnsubscribeMode.Hosted && links is not null &&
            await links.CreateAsync(ct) is { } link) submission=submission.WithUnsubscribeLink(link);
        return await store.EnqueueAsync(fence,submission,ct);
    }
}
