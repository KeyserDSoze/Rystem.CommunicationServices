using Rystem.CommunicationServices.Business.Administration;

namespace Rystem.CommunicationServices.Business.Email;

// Administrative snapshot only. Never infer dispatch permission from membership alone.
public sealed record StoredSenderGroup(Guid TenantId, Guid Id, string Name, bool Enabled, long Version, IReadOnlyList<Guid> SenderIds,
    Guid ServiceId = default);
public sealed record SenderGroupResult(DomainStatus Status, StoredSenderGroup? Group = null, DomainReason Reason = DomainReason.None);
public sealed record SenderGroupListResult(DomainStatus Status, IReadOnlyList<StoredSenderGroup>? Groups = null);

public interface ISenderGroupStore
{
    Task<SenderGroupResult> CreateAsync(MembershipActor actor, string? name, CancellationToken ct, Guid? serviceId = null);
    Task<SenderGroupResult> SetEnabledAsync(MembershipActor actor, Guid groupId, long expectedVersion, bool enabled, CancellationToken ct);
    Task<SenderGroupResult> SetMemberAsync(MembershipActor actor, Guid groupId, long expectedVersion, Guid senderId, bool included, CancellationToken ct);
    Task<SenderGroupListResult> ListAsync(MembershipActor actor, Guid? after, int limit, CancellationToken ct,
        Guid? serviceId = null);
}
