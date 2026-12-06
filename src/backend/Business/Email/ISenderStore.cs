using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Business.Email;

// Enabled is administrative intent, not a current authorization decision.
public sealed record StoredSender(SenderIdentity Identity, long Version);
public sealed record SenderResult(DomainStatus Status, StoredSender? Sender = null);
public sealed record SenderListResult(DomainStatus Status, IReadOnlyList<StoredSender>? Senders = null);

public interface ISenderStore
{
    Task<SenderResult> CreateAsync(MembershipActor actor, Guid domainId, string? address, CancellationToken ct);
    Task<SenderResult> SetEnabledAsync(MembershipActor actor, Guid senderId, bool enabled, CancellationToken ct);
    Task<SenderListResult> ListAsync(MembershipActor actor, Guid? after, int limit, CancellationToken ct);
}
