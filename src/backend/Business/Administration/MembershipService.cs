using Rystem.CommunicationServices.Domains.Administration;
using Rystem.CommunicationServices.Domains.Marketplace;

namespace Rystem.CommunicationServices.Business.Administration;

public sealed record MembershipActor(Guid TenantId, Guid AdministratorId, long Version);
public enum MembershipStatus { Success, Invalid, Forbidden, NotFound, Conflict, PasswordRejected, CodeRejected, Throttled }
public sealed record MembershipResult(MembershipStatus Status, AdministratorMembership? Member = null);

public interface IMembershipStore
{
    Task<IReadOnlyList<AdministratorMembership>> ListAsync(Guid tenantId, CancellationToken ct);
    Task<MembershipResult> CreateAsync(MembershipActor actor, Administrator administrator, CancellationToken ct);
    Task<MembershipStatus> SetEnabledAsync(MembershipActor actor, Guid targetId, bool enabled, CancellationToken ct);
    /// <summary>A colleague in the Entra tenant that bought the organization's subscription; NotFound without one.</summary>
    Task<MembershipResult> CreateEntraAsync(MembershipActor actor, Guid administratorId, Guid objectId, string username,
        string? label, CancellationToken ct);
    Task<MembershipStatus> ResetPasswordAsync(MembershipActor actor, Guid targetId, string newHash, CancellationToken ct);
}

public sealed class MembershipService(IMembershipStore store, IAdministratorPasswordHasher hasher, MfaService mfa)
{
    public Task<IReadOnlyList<AdministratorMembership>> ListAsync(Guid tenantId, CancellationToken ct) =>
        store.ListAsync(tenantId, ct);

    public async Task<MembershipResult> CreateAsync(MembershipActor actor, string? username,
        string? initialPassword, CancellationToken ct)
    {
        if (!Organization.IsValidUsername(username))
            return new(MembershipStatus.Invalid);
        if (!Administrator.IsAcceptableTemporary(initialPassword))
            return new(MembershipStatus.PasswordRejected);
        var administrator = new Administrator(actor.TenantId, Guid.NewGuid(), username!,
            hasher.Hash(initialPassword!), true, 0);
        return await store.CreateAsync(actor, administrator, ct);
    }

    public async Task<MembershipResult> CreateEntraAsync(MembershipActor actor, Guid objectId, string? label,
        CancellationToken ct)
    {
        label = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
        if (objectId == Guid.Empty || label is { Length: > 320 } || label?.Any(char.IsControl) == true)
            return new(MembershipStatus.Invalid);
        return await store.CreateEntraAsync(actor, Guid.NewGuid(), objectId, CustomerNames.Username(label), label, ct);
    }

    public Task<MembershipStatus> SetEnabledAsync(MembershipActor actor, Guid targetId, bool enabled, CancellationToken ct) =>
        store.SetEnabledAsync(actor, targetId, enabled, ct);

    /// <summary>The actor confirms with their own code; the target loses its sessions and second factor. Without a
    /// temporary password only an account of Microsoft Entra ID, which has none, can be reset.</summary>
    public async Task<MembershipStatus> ResetPasswordAsync(MembershipActor actor, Guid targetId, string? temporaryPassword,
        string? code, CancellationToken ct)
    {
        if (temporaryPassword is not null && !Administrator.IsAcceptableTemporary(temporaryPassword))
            return MembershipStatus.PasswordRejected;
        return await mfa.ConfirmActorAsync(actor.TenantId, actor.AdministratorId, code, ct) switch
        {
            MfaStatus.Success => await store.ResetPasswordAsync(actor, targetId,
                temporaryPassword is null ? Administrator.ExternalHash : hasher.Hash(temporaryPassword), ct),
            MfaStatus.CodeRejected => MembershipStatus.CodeRejected,
            MfaStatus.Throttled => MembershipStatus.Throttled,
            _ => MembershipStatus.Forbidden
        };
    }
}
