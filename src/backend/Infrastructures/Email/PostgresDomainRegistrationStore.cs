using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class PostgresDomainRegistrationStore(TenantDatabase database) : IDomainRegistrationStore
{
    private const string Columns = "tenant_id, id, name, txt_value, COALESCE(verified_until > statement_timestamp(), false), verified_until";

    public async Task<IReadOnlyList<DomainRegistration>> ListAsync(Guid tenantId, Guid? after, int limit, CancellationToken ct)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        await using var scope = await database.OpenAsync(tenantId, ct);
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM email_domains WHERE tenant_id = @tenant AND (@after IS NULL OR id > @after) ORDER BY id LIMIT @limit",
            scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("after", NpgsqlDbType.Uuid, (object?)after ?? DBNull.Value);
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<DomainRegistration>();
        while (await reader.ReadAsync(ct)) result.Add(Read(reader));
        return result;
    }

    public async Task<DomainResult> RegisterAsync(MembershipActor actor, Guid id, string name, string token, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await LockActorAsync(scope, actor, ct)) return new(DomainStatus.Forbidden);
        await using var count = new NpgsqlCommand("SELECT count(*) FROM email_domains WHERE tenant_id = @tenant", scope.Connection, scope.Transaction);
        count.Parameters.AddWithValue("tenant", actor.TenantId);
        if ((long)(await count.ExecuteScalarAsync(ct))! >= 100) return new(DomainStatus.Conflict);
        await using var insert = new NpgsqlCommand("""
            INSERT INTO email_domains(tenant_id, id, name, txt_value)
            VALUES (@tenant, @id, @name, @token)
            ON CONFLICT (tenant_id, name) DO NOTHING
            """, scope.Connection, scope.Transaction);
        insert.Parameters.AddWithValue("tenant", actor.TenantId);
        insert.Parameters.AddWithValue("id", id);
        insert.Parameters.AddWithValue("name", name);
        insert.Parameters.AddWithValue("token", token);
        if (await insert.ExecuteNonQueryAsync(ct) != 1) return new(DomainStatus.Conflict);
        await AuditAsync(scope, actor, id, "domain.registered", ct);
        await scope.Transaction.CommitAsync(ct);
        return new(DomainStatus.Success, new(actor.TenantId, id, name, token, false, null));
    }

    public async Task<(DomainStatus Status, DomainVerification? Attempt)> BeginVerificationAsync(MembershipActor actor, Guid id, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await LockActorAsync(scope, actor, ct)) return (DomainStatus.Forbidden, null);
        await using var command = new NpgsqlCommand(
            $"UPDATE email_domains SET verification_version = verification_version + 1 WHERE tenant_id = @tenant AND id = @id RETURNING {Columns}, verification_version",
            scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("tenant", actor.TenantId);
        command.Parameters.AddWithValue("id", id);
        DomainVerification attempt;
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return (DomainStatus.NotFound, null);
            attempt = new(Read(reader), reader.GetInt64(6));
        }
        await scope.Transaction.CommitAsync(ct);
        return (DomainStatus.Success, attempt);
    }

    public async Task<DomainResult> CompleteVerificationAsync(MembershipActor actor, DomainVerification attempt, bool matched, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await LockActorAsync(scope, actor, ct)) return new(DomainStatus.Forbidden);
        await using var command = new NpgsqlCommand($"""
            UPDATE email_domains SET claimed = claimed OR @matched,
                verified_until = CASE WHEN @matched THEN statement_timestamp() + interval '24 hours' ELSE NULL END
            WHERE tenant_id = @tenant AND id = @id AND verification_version = @version
            RETURNING {Columns}
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("matched", matched);
        command.Parameters.AddWithValue("tenant", actor.TenantId);
        command.Parameters.AddWithValue("id", attempt.Domain.Id);
        command.Parameters.AddWithValue("version", attempt.Version);
        DomainRegistration result;
        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return new(DomainStatus.Conflict);
            result = Read(reader);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation &&
            ex.ConstraintName == "email_domains_claimed_name")
        {
            return new(DomainStatus.Conflict);
        }
        await AuditAsync(scope, actor, attempt.Domain.Id, matched ? "domain.verified" : "domain.proof_missing", ct);
        await scope.Transaction.CommitAsync(ct);
        return new(matched ? DomainStatus.Success : DomainStatus.ProofMissing, result);
    }

    private static async Task<bool> LockActorAsync(TenantTransaction scope, MembershipActor actor, CancellationToken ct)
    {
        await using var tenant = new NpgsqlCommand("SELECT id FROM tenants WHERE id = @tenant AND active FOR UPDATE", scope.Connection, scope.Transaction);
        tenant.Parameters.AddWithValue("tenant", actor.TenantId);
        if (await tenant.ExecuteScalarAsync(ct) is null) return false;
        await using var check = new NpgsqlCommand("""
            SELECT id FROM administrators WHERE tenant_id = @tenant AND id = @actor
                AND version = @version AND enabled AND NOT must_change_password FOR UPDATE
            """, scope.Connection, scope.Transaction);
        check.Parameters.AddWithValue("tenant", actor.TenantId);
        check.Parameters.AddWithValue("actor", actor.AdministratorId);
        check.Parameters.AddWithValue("version", actor.Version);
        return await check.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task AuditAsync(TenantTransaction scope, MembershipActor actor, Guid id, string action, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO email_domain_audit(id, tenant_id, domain_id, actor_administrator_id, action)
            VALUES (@event, @tenant, @domain, @actor, @action)
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("event", Guid.NewGuid());
        command.Parameters.AddWithValue("tenant", actor.TenantId);
        command.Parameters.AddWithValue("domain", id);
        command.Parameters.AddWithValue("actor", actor.AdministratorId);
        command.Parameters.AddWithValue("action", action);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static DomainRegistration Read(NpgsqlDataReader reader) => new(reader.GetGuid(0), reader.GetGuid(1),
        reader.GetString(2), reader.GetString(3), reader.GetBoolean(4),
        reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5));
}
