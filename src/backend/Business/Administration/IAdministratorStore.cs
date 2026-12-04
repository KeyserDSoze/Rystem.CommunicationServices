using Rystem.CommunicationServices.Domains.Administration;

namespace Rystem.CommunicationServices.Business.Administration;

public interface IAdministratorStore
{
    Task<Administrator?> FindBootstrapAsync(CancellationToken ct = default);
    Task<bool> TryBootstrapAsync(Administrator administrator, CancellationToken ct = default);
    Task<Administrator?> FindByUsernameAsync(Guid tenantId, string username, CancellationToken ct = default);
    Task<Administrator?> FindAsync(Guid tenantId, Guid administratorId, CancellationToken ct = default);
    Task<bool> TryReplacePasswordAsync(Guid tenantId, Guid administratorId, long expectedVersion,
        string newHash, CancellationToken ct = default);
}

public interface IAdministratorPasswordHasher
{
    string Hash(string password);
    bool Verify(string hash, string password);
}
