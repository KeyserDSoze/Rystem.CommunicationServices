using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Administration;

public sealed class PostgresAdministratorStore : IAdministratorStore
{
    public PostgresAdministratorStore(NpgsqlDataSource dataSource) { }
    public Task MigrateAsync(CancellationToken ct = default) => throw new NotImplementedException();
    public Task<Administrator?> FindBootstrapAsync(CancellationToken ct = default) => throw new NotImplementedException();
    public Task<bool> TryBootstrapAsync(Administrator administrator, CancellationToken ct = default) => throw new NotImplementedException();
    public Task<Administrator?> FindAsync(Guid tenantId, Guid administratorId, CancellationToken ct = default) => throw new NotImplementedException();
    public Task<bool> TryReplacePasswordAsync(Guid tenantId, Guid administratorId, long expectedVersion,
        string newHash, CancellationToken ct = default) => throw new NotImplementedException();
}
