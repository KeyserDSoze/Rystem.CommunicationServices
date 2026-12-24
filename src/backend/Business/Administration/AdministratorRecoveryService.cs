using Rystem.CommunicationServices.Domains.Administration;

namespace Rystem.CommunicationServices.Business.Administration;

public sealed record RecoveredAdministrator(Guid TenantId, Guid Id);

public interface IAdministratorRecoveryStore
{
    Task<RecoveredAdministrator?> RecoverAsync(Guid? tenantId, string username, string newHash, string throttleName,
        CancellationToken ct);
}

/// <summary>Offline recovery with owner database access. No HTTP route uses it.</summary>
public sealed class AdministratorRecoveryService(IAdministratorRecoveryStore store, IAdministratorPasswordHasher hasher)
{
    /// <summary>A null organization means the platform administrator. Returns null when nothing was changed.</summary>
    public async Task<RecoveredAdministrator?> RecoverAsync(Guid? tenantId, string? username, string? temporaryPassword,
        CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || username is not { Length: >= 1 and <= 64 } ||
            !Administrator.IsAcceptableTemporary(temporaryPassword))
            return null;
        return await store.RecoverAsync(tenantId, username, hasher.Hash(temporaryPassword!),
            LoginThrottlePolicy.Name(tenantId, username), ct);
    }
}
