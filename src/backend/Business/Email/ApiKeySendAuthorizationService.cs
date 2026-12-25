using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Business.Email;

// Trusted internal snapshot, not an externally supplied permit. Null GroupId/GroupVersion means direct grant.
// PortalTest marks a message an administrator sent from the portal and Mailbox one a mail user submitted: neither has
// an API key, so KeyId is empty.
public sealed record ApiKeySendFence(Guid TenantId, Guid KeyId, Guid SenderId, Guid DomainId, string Address,
    string DomainName, long TenantVersion, long SenderVersion, long DomainVersion, Guid? GroupId, long? GroupVersion,
    bool PortalTest = false, bool Mailbox = false);

public interface IApiKeySendAuthorizationStore
{
    Task<ApiKeySendFence?> ReadAsync(Guid tenantId, Guid keyId, Guid senderId, CancellationToken ct);
    Task<bool> IsCurrentAsync(ApiKeySendFence fence, CancellationToken ct);
}

public sealed class ApiKeySendAuthorizationService(IApiKeySendAuthorizationStore store, DomainAdmissionPolicy policy)
{
    public async Task<ApiKeySendFence?> AuthorizeAsync(AuthenticatedApiKey identity, Guid senderId, string? from, CancellationToken ct)
    {
        if (identity is null || identity.TenantId==Guid.Empty || identity.KeyId==Guid.Empty ||
            senderId==Guid.Empty || SenderAddress.Normalize(from) is not { } address) return null;
        var fence = await store.ReadAsync(identity.TenantId,identity.KeyId,senderId,ct);
        if (fence is null || fence.TenantId!=identity.TenantId || fence.KeyId!=identity.KeyId ||
            fence.SenderId!=senderId || !string.Equals(fence.Address,address,StringComparison.Ordinal) ||
            !IsEligible(fence,policy)) return null;
        return await store.IsCurrentAsync(fence,ct) ? fence : null;
    }

    public Task<bool> IsCurrentAsync(ApiKeySendFence fence, CancellationToken ct) =>
        fence is not null && IsEligible(fence,policy) ? store.IsCurrentAsync(fence,ct) : Task.FromResult(false);

    internal static bool IsEligible(ApiKeySendFence fence, DomainAdmissionPolicy policy) =>
        fence.TenantId!=Guid.Empty && (fence.PortalTest || fence.Mailbox ? fence.KeyId==Guid.Empty && fence.GroupId is null : fence.KeyId!=Guid.Empty) &&
        fence.SenderId!=Guid.Empty && fence.DomainId!=Guid.Empty &&
        fence.TenantVersion>=0 && fence.SenderVersion>=0 && fence.DomainVersion>=0 &&
        (fence.GroupId is null && fence.GroupVersion is null ||
            fence.GroupId is { } group && group!=Guid.Empty && fence.GroupVersion is >=0) &&
        string.Equals(DomainName.Normalize(fence.DomainName),fence.DomainName,StringComparison.Ordinal) &&
        policy.IsAllowed(fence.DomainName) &&
        SenderAddress.Normalize(fence.Address) is { } normalized &&
        string.Equals(normalized,fence.Address,StringComparison.Ordinal) &&
        string.Equals(normalized[(normalized.LastIndexOf('@')+1)..],fence.DomainName,StringComparison.Ordinal);
}
