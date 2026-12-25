using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Business.Email;

public enum OutboxEnqueueStatus { Denied, Enqueued, Duplicate, Conflict, Throttled, CapacityExceeded, RecipientSuppressed, TransportNotConfigured, SenderDomainNotReady }
public sealed record OutboxEnqueueResult(OutboxEnqueueStatus Status, Guid? MessageId = null);

public interface IEmailOutboxStore
{
    Task<OutboxEnqueueResult> EnqueueAsync(ApiKeySendFence fence, EmailSubmission submission, CancellationToken ct);
}

// This is the only submission path; do not reserve quota separately before calling it.
public sealed class EmailOutboxService(IEmailOutboxStore store, DomainAdmissionPolicy policy)
{
    public Task<OutboxEnqueueResult> EnqueueAsync(ApiKeySendFence fence, EmailSubmission submission, CancellationToken ct) =>
        fence is not null && submission is not null && ApiKeySendAuthorizationService.IsEligible(fence,policy) &&
        fence.SenderId==submission.SenderId && string.Equals(fence.Address,submission.From,StringComparison.Ordinal)
            ? store.EnqueueAsync(fence,submission,ct)
            : Task.FromResult(new OutboxEnqueueResult(OutboxEnqueueStatus.Denied));
}
