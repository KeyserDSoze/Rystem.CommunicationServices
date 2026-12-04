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
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        // Recheck the platform role and credential version inside the write transaction.
        await using (var actor = new NpgsqlCommand("""
            SELECT id FROM administrators
            WHERE tenant_id = @tenant AND id = @actor AND version = @version AND is_bootstrap AND NOT must_change_password
            FOR SHARE
            """, connection, transaction))
        {
            actor.Parameters.AddWithValue("tenant", actorTenantId);
            actor.Parameters.AddWithValue("actor", actorId);
            actor.Parameters.AddWithValue("version", actorVersion);
            if (await actor.ExecuteScalarAsync(ct) is null) return null;
        }

        await using var tenant = new NpgsqlCommand(
            "INSERT INTO tenants(id, name) VALUES (@tenant, @name) RETURNING created_at", connection, transaction);
        tenant.Parameters.AddWithValue("tenant", administrator.TenantId);
        tenant.Parameters.AddWithValue("name", name);
        var createdAt = (DateTime)(await tenant.ExecuteScalarAsync(ct))!;

        await using var insert = new NpgsqlCommand("""
            INSERT INTO administrators(tenant_id, id, username, password_hash, must_change_password, version, is_bootstrap)
            VALUES (@tenant, @id, @username, @hash, true, 0, false)
            """, connection, transaction);
        insert.Parameters.AddWithValue("tenant", administrator.TenantId);
        insert.Parameters.AddWithValue("id", administrator.Id);
        insert.Parameters.AddWithValue("username", administrator.Username);
        insert.Parameters.AddWithValue("hash", administrator.PasswordHash);
        await insert.ExecuteNonQueryAsync(ct);

        await using var audit = new NpgsqlCommand("""
            INSERT INTO organization_audit(id, tenant_id, actor_tenant_id, actor_administrator_id, action)
            VALUES (@id, @tenant, @actorTenant, @actor, 'organization.created')
            """, connection, transaction);
        audit.Parameters.AddWithValue("id", Guid.NewGuid());
        audit.Parameters.AddWithValue("tenant", administrator.TenantId);
        audit.Parameters.AddWithValue("actorTenant", actorTenantId);
        audit.Parameters.AddWithValue("actor", actorId);
        await audit.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        return new Organization(administrator.TenantId, name, new DateTimeOffset(createdAt, TimeSpan.Zero));
    }
}
