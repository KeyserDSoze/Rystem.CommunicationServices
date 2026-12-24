using Rystem.CommunicationServices.Domains.Administration;

namespace Rystem.CommunicationServices.Business.Administration;

public sealed record MembershipActor(Guid TenantId, Guid AdministratorId, long Version);
public enum MembershipStatus { Success, Invalid, Forbidden, NotFound, Conflict, PasswordRejected, CodeRejected, Throttled }
public sealed record MembershipResult(MembershipStatus Status, AdministratorMembership? Member = null);

public interface IMembershipStore
{
    Task<IReadOnlyList<AdministratorMembership>> ListAsync(Guid tenantId, CancellationToken ct);
    Task<MembershipResult> CreateAsync(MembershipActor actor, Administrator administrator, CancellationToken ct);
    Task<MembershipStatus> SetEnabledAsync(MembershipActor actor, Guid targetId, bool enabled, CancellationToken ct);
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

    public Task<MembershipStatus> SetEnabledAsync(MembershipActor actor, Guid targetId, bool enabled, CancellationToken ct) =>
        store.SetEnabledAsync(actor, targetId, enabled, ct);

    /// <summary>The actor confirms with their own code; the target loses its sessions and second factor.</summary>
    public async Task<MembershipStatus> ResetPasswordAsync(MembershipActor actor, Guid targetId, string? temporaryPassword,
        string? code, CancellationToken ct)
    {
        if (!Administrator.IsAcceptableTemporary(temporaryPassword)) return MembershipStatus.PasswordRejected;
        return await mfa.ConfirmActorAsync(actor.TenantId, actor.AdministratorId, code, ct) switch
        {
            MfaStatus.Success => await store.ResetPasswordAsync(actor, targetId, hasher.Hash(temporaryPassword!), ct),
            MfaStatus.CodeRejected => MembershipStatus.CodeRejected,
            MfaStatus.Throttled => MembershipStatus.Throttled,
            _ => MembershipStatus.Forbidden
        };
    }
}
