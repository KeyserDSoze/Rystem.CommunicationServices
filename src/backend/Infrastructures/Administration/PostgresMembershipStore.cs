using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Administration;

public sealed class PostgresMembershipStore(TenantDatabase database, NpgsqlDataSource authentication) : IMembershipStore
{
    private const string Columns = "tenant_id, id, username, enabled, must_change_password, is_bootstrap";

    public async Task<IReadOnlyList<AdministratorMembership>> ListAsync(Guid tenantId, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(tenantId, ct);
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM administrators WHERE tenant_id = @tenant ORDER BY username, id", scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("tenant", tenantId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var members = new List<AdministratorMembership>();
        while (await reader.ReadAsync(ct)) members.Add(Read(reader));
        return members;
    }

    public async Task<MembershipResult> CreateAsync(MembershipActor actor, Administrator administrator, CancellationToken ct)
    {
        if (administrator.TenantId != actor.TenantId || administrator.IsBootstrap)
            return new(MembershipStatus.Forbidden);

        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        var connection = scope.Connection;
        var transaction = scope.Transaction;
        if (!await LockAndCheckActorAsync(connection, transaction, actor, ct))
            return new(MembershipStatus.Forbidden);

        await using var insert = new NpgsqlCommand("""
            INSERT INTO administrators(tenant_id, id, username, password_hash, must_change_password, version, is_bootstrap, enabled)
            VALUES (@tenant, @id, @username, @hash, true, 0, false, true)
            ON CONFLICT (tenant_id, username) DO NOTHING
            """, connection, transaction);
        insert.Parameters.AddWithValue("tenant", actor.TenantId);
        insert.Parameters.AddWithValue("id", administrator.Id);
        insert.Parameters.AddWithValue("username", administrator.Username);
        insert.Parameters.AddWithValue("hash", administrator.PasswordHash);
        if (await insert.ExecuteNonQueryAsync(ct) != 1) return new(MembershipStatus.Conflict);

        await AuditAsync(connection, transaction, actor, administrator.Id, "administrator.created", ct);
        await transaction.CommitAsync(ct);
        return new(MembershipStatus.Success, new AdministratorMembership(actor.TenantId, administrator.Id,
            administrator.Username, true, true, false));
    }

    public async Task<MembershipStatus> SetEnabledAsync(MembershipActor actor, Guid targetId, bool enabled, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        var connection = scope.Connection;
        var transaction = scope.Transaction;
        if (!await LockAndCheckActorAsync(connection, transaction, actor, ct)) return MembershipStatus.Forbidden;

        AdministratorMembership target;
        await using (var select = new NpgsqlCommand(
            $"SELECT {Columns} FROM administrators WHERE tenant_id = @tenant AND id = @target FOR UPDATE", connection, transaction))
        {
            select.Parameters.AddWithValue("tenant", actor.TenantId);
            select.Parameters.AddWithValue("target", targetId);
            await using var reader = await select.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return MembershipStatus.NotFound;
            target = Read(reader);
        }
        if (target.Enabled == enabled)
        {
            await transaction.CommitAsync(ct);
            return MembershipStatus.Success;
        }
        if (!enabled)
        {
            await using var count = new NpgsqlCommand(
                "SELECT count(*) FROM administrators WHERE tenant_id = @tenant AND enabled", connection, transaction);
            count.Parameters.AddWithValue("tenant", actor.TenantId);
            if (!target.CanDisable((long)(await count.ExecuteScalarAsync(ct))!)) return MembershipStatus.Conflict;
        }
        await using var update = new NpgsqlCommand("""
            UPDATE administrators SET enabled = @enabled, version = version + 1
            WHERE tenant_id = @tenant AND id = @target
            """, connection, transaction);
        update.Parameters.AddWithValue("enabled", enabled);
        update.Parameters.AddWithValue("tenant", actor.TenantId);
        update.Parameters.AddWithValue("target", targetId);
        await update.ExecuteNonQueryAsync(ct);

        await using var revoke = new NpgsqlCommand(
            "DELETE FROM admin_sessions WHERE tenant_id = @tenant AND administrator_id = @target", connection, transaction);
        revoke.Parameters.AddWithValue("tenant", actor.TenantId);
        revoke.Parameters.AddWithValue("target", targetId);
        await revoke.ExecuteNonQueryAsync(ct);

        await AuditAsync(connection, transaction, actor, targetId,
            enabled ? "administrator.enabled" : "administrator.disabled", ct);
        await transaction.CommitAsync(ct);
        return MembershipStatus.Success;
    }

    // Only the authentication role touches password hashes; the function repeats the actor checks above.
    public async Task<MembershipStatus> ResetPasswordAsync(MembershipActor actor, Guid targetId, string newHash, CancellationToken ct)
    {
        await using var command = authentication.CreateCommand("SELECT rystem_reset_password(@tenant, @actor, @version, @target, @hash)");
        command.Parameters.AddWithValue("tenant", actor.TenantId);
        command.Parameters.AddWithValue("actor", actor.AdministratorId);
        command.Parameters.AddWithValue("version", actor.Version);
        command.Parameters.AddWithValue("target", targetId);
        command.Parameters.AddWithValue("hash", newHash);
        return await command.ExecuteScalarAsync(ct) switch
        {
            0 => MembershipStatus.Success,
            2 => MembershipStatus.NotFound,
            _ => MembershipStatus.Forbidden
        };
    }

    private static async Task<bool> LockAndCheckActorAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        MembershipActor actor, CancellationToken ct)
    {
        // Serialize all membership changes on the tenant row, before reading actor or target.
        await using var tenant = new NpgsqlCommand("SELECT id FROM tenants WHERE id = @tenant AND active FOR UPDATE", connection, transaction);
        tenant.Parameters.AddWithValue("tenant", actor.TenantId);
        if (await tenant.ExecuteScalarAsync(ct) is null) return false;

        await using var check = new NpgsqlCommand("""
            SELECT id FROM administrators WHERE tenant_id = @tenant AND id = @actor
                AND version = @version AND enabled AND NOT must_change_password FOR UPDATE
            """, connection, transaction);
        check.Parameters.AddWithValue("tenant", actor.TenantId);
        check.Parameters.AddWithValue("actor", actor.AdministratorId);
        check.Parameters.AddWithValue("version", actor.Version);
        return await check.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task AuditAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        MembershipActor actor, Guid targetId, string action, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO administrator_audit(id, tenant_id, actor_administrator_id, target_administrator_id, action)
            VALUES (@id, @tenant, @actor, @target, @action)
            """, connection, transaction);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("tenant", actor.TenantId);
        command.Parameters.AddWithValue("actor", actor.AdministratorId);
        command.Parameters.AddWithValue("target", targetId);
        command.Parameters.AddWithValue("action", action);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static AdministratorMembership Read(NpgsqlDataReader reader) =>
        new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
            reader.GetBoolean(3), reader.GetBoolean(4), reader.GetBoolean(5));
}
