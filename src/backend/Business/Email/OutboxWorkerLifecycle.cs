using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Business.Email;

public enum OutboxCompletion { Retry = 1, PermanentFailure = 2, Accepted = 3, Uncertain = 4 }
public sealed record OutboxLeaseReference(Guid TenantId, Guid MessageId, [property:JsonIgnore] Guid LeaseId)
{
    public override string ToString() => "OutboxLeaseReference [redacted]";
}

public sealed record OutboxLease(OutboxLeaseReference Reference, DateTimeOffset LeaseUntil, int AttemptCount,
    [property:JsonIgnore] ApiKeySendFence Fence, [property:JsonIgnore] EmailSubmission Submission,
    [property:JsonIgnore] string? FromDisplayName = null)
{
    public override string ToString() => "OutboxLease [redacted]";
}

public interface IOutboxWorkerStore
{
    Task<OutboxLease?> ClaimAsync(CancellationToken ct);
    Task<Guid?> BeginHandoffAsync(OutboxLeaseReference reference,DkimHandoffRevision revision,CancellationToken ct);
    Task<bool> CompleteAsync(OutboxLeaseReference reference,OutboxCompletion completion,CancellationToken ct);
}

// No SMTP or hosted service here. A successful begin is a durable marker, not an external atomic send.
public sealed class OutboxWorkerLifecycle(IOutboxWorkerStore store,DomainAdmissionPolicy policy)
{
    public Task<OutboxLease?> ClaimAsync(CancellationToken ct) => store.ClaimAsync(ct);

    public Task<Guid?> BeginHandoffAsync(OutboxLease lease,DkimHandoffRevision revision,CancellationToken ct) =>
        lease is not null && lease.Reference.TenantId==lease.Fence.TenantId &&
        lease.Fence.SenderId==lease.Submission.SenderId &&
        string.Equals(lease.Fence.Address,lease.Submission.From,StringComparison.Ordinal) &&
        revision is not null && revision.Matches(lease.Fence) &&
        ApiKeySendAuthorizationService.IsEligible(lease.Fence,policy)
            ? store.BeginHandoffAsync(lease.Reference,revision,ct) : Task.FromResult<Guid?>(null);

    public Task<bool> CompleteAsync(OutboxLease lease,OutboxCompletion completion,CancellationToken ct) =>
        lease is not null && Enum.IsDefined(completion)
            ? store.CompleteAsync(lease.Reference,completion,ct) : Task.FromResult(false);
}
