using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Administration;

public sealed class PostgresOrganizationStore(NpgsqlDataSource dataSource, TenantDatabase database) : IOrganizationStore
{
    public async Task<Organization?> FindAsync(Guid tenantId, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(tenantId, ct);
        await using var command = new NpgsqlCommand("SELECT id, name, created_at FROM tenants WHERE id = @tenant", scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("tenant", tenantId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new Organization(reader.GetGuid(0), reader.GetString(1),
            reader.GetFieldValue<DateTimeOffset>(2)) : null;
    }

    public async Task<Organization?> CreateAsync(Guid actorTenantId, Guid actorId, long actorVersion,
        string name, Administrator administrator, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT rystem_provision(@actorTenant, @actor, @version, @tenant, @id, @name, @username, @hash)");
        command.Parameters.AddWithValue("actorTenant", actorTenantId);
        command.Parameters.AddWithValue("actor", actorId);
        command.Parameters.AddWithValue("version", actorVersion);
        command.Parameters.AddWithValue("tenant", administrator.TenantId);
        command.Parameters.AddWithValue("id", administrator.Id);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("username", administrator.Username);
        command.Parameters.AddWithValue("hash", administrator.PasswordHash);
        var created = await command.ExecuteScalarAsync(ct);
        return created is DateTime time ? new Organization(administrator.TenantId, name,
            new DateTimeOffset(time, TimeSpan.Zero)) : null;
    }
}
