using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Business.Email;

// Enabled is administrative intent, not a current authorization decision.
// Version fences authorization; ProfileVersion covers only the display name.
public sealed record StoredSender(SenderIdentity Identity, long Version, string? DisplayName = null, long ProfileVersion = 0,
    Guid ServiceId = default);
public sealed record SenderResult(DomainStatus Status, StoredSender? Sender = null, DomainReason Reason = DomainReason.None);
public sealed record SenderListResult(DomainStatus Status, IReadOnlyList<StoredSender>? Senders = null);

public interface ISenderStore
{
    Task<SenderResult> CreateAsync(MembershipActor actor, Guid domainId, string? address, string? displayName, CancellationToken ct);
    Task<SenderResult> SetDisplayNameAsync(MembershipActor actor, Guid senderId, long expectedVersion, string? displayName, CancellationToken ct);
    Task<SenderResult> SetEnabledAsync(MembershipActor actor, Guid senderId, bool enabled, CancellationToken ct);
    Task<SenderListResult> ListAsync(MembershipActor actor, Guid? after, int limit, CancellationToken ct,
        Guid? serviceId = null);
}
