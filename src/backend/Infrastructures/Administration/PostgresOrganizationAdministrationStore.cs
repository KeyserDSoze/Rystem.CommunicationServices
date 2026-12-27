using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Administration;

public sealed class PostgresOrganizationAdministrationStore(TenantDatabase database) : IOrganizationAdministrationStore
{
    public async Task<IReadOnlyList<AdministrationAuditEvent>> ListAuditAsync(Guid tenantId, int limit, CancellationToken ct)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        await using var scope = await database.OpenAsync(tenantId, ct);
        await using var command = new NpgsqlCommand("""
            SELECT id, tenant_id, actor_tenant_id, actor_administrator_id, target_administrator_id, action, occurred_at
            FROM (
                SELECT id, tenant_id, tenant_id AS actor_tenant_id, actor_administrator_id,
                    target_administrator_id, action, occurred_at FROM administrator_audit WHERE tenant_id = @tenant
                UNION ALL
                SELECT id, tenant_id, actor_tenant_id, actor_administrator_id,
                    NULL::uuid AS target_administrator_id, action, occurred_at FROM organization_audit WHERE tenant_id = @tenant
            ) events ORDER BY occurred_at DESC, id DESC LIMIT @limit
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var events = new List<AdministrationAuditEvent>();
        while (await reader.ReadAsync(ct))
            events.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.IsDBNull(3) ? null : reader.GetGuid(3),
                reader.IsDBNull(4) ? null : reader.GetGuid(4), reader.GetString(5), reader.GetFieldValue<DateTimeOffset>(6)));
        return events;
    }

    public async Task<bool> RenameAsync(MembershipActor actor, string name, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        var connection = scope.Connection;
        var transaction = scope.Transaction;
        // Match membership's tenant-first lock order and recheck the authenticated actor.
        await using var tenant = new NpgsqlCommand("SELECT name FROM tenants WHERE id = @tenant AND active FOR UPDATE", connection, transaction);
        tenant.Parameters.AddWithValue("tenant", actor.TenantId);
        if (await tenant.ExecuteScalarAsync(ct) is not string existingName) return false;
        await using var check = new NpgsqlCommand("""
            SELECT id FROM administrators WHERE tenant_id = @tenant AND id = @actor
                AND version = @version AND enabled AND NOT must_change_password FOR UPDATE
            """, connection, transaction);
        check.Parameters.AddWithValue("tenant", actor.TenantId);
        check.Parameters.AddWithValue("actor", actor.AdministratorId);
        check.Parameters.AddWithValue("version", actor.Version);
        if (await check.ExecuteScalarAsync(ct) is null) return false;
        if (string.Equals(name, existingName, StringComparison.Ordinal))
        {
            await transaction.CommitAsync(ct);
            return true;
        }

        await using var update = new NpgsqlCommand("UPDATE tenants SET name = @name WHERE id = @tenant", connection, transaction);
        update.Parameters.AddWithValue("name", name);
        update.Parameters.AddWithValue("tenant", actor.TenantId);
        await update.ExecuteNonQueryAsync(ct);
        await using var audit = new NpgsqlCommand("""
            INSERT INTO organization_audit(id, tenant_id, actor_tenant_id, actor_administrator_id, action)
            VALUES (@id, @tenant, @tenant, @actor, 'organization.renamed')
            """, connection, transaction);
        audit.Parameters.AddWithValue("id", Guid.NewGuid());
        audit.Parameters.AddWithValue("tenant", actor.TenantId);
        audit.Parameters.AddWithValue("actor", actor.AdministratorId);
        await audit.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }
}
