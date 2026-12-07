using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Business.Email;

public enum SendAdmissionStatus { Denied, Reserved, Throttled }

public interface ISendAdmissionStore
{
    Task<SendAdmissionStatus> ReserveAsync(ApiKeySendFence fence, CancellationToken ct);
}

// A quota reservation is not a durable enqueue, idempotency record or transport permit.
public sealed class SendAdmissionService(ISendAdmissionStore store, DomainAdmissionPolicy policy)
{
    public Task<SendAdmissionStatus> ReserveAsync(ApiKeySendFence fence, CancellationToken ct) =>
        fence is not null && ApiKeySendAuthorizationService.IsEligible(fence,policy)
            ? store.ReserveAsync(fence,ct)
            : Task.FromResult(SendAdmissionStatus.Denied);
}
