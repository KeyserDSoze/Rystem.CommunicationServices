using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class PostgresDomainRegistrationStore(TenantDatabase database) : IDomainRegistrationStore
{
    private const string Columns = "tenant_id, id, name, txt_value, COALESCE(verified_until > statement_timestamp(), false) AND enabled AND NOT retired, verified_until, enabled, claimed, service_id";

    public async Task<IReadOnlyList<DomainRegistration>> ListAsync(Guid tenantId, Guid? after, int limit, CancellationToken ct,
        Guid? serviceId = null)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        await using var scope = await database.OpenAsync(tenantId, ct);
        await using var command = new NpgsqlCommand(
            $"""
            SELECT {Columns} FROM email_domains WHERE tenant_id = @tenant AND NOT retired AND (@after IS NULL OR id > @after)
                AND (@service IS NULL OR service_id = @service) ORDER BY id LIMIT @limit
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("service", NpgsqlDbType.Uuid, (object?)serviceId ?? DBNull.Value);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("after", NpgsqlDbType.Uuid, (object?)after ?? DBNull.Value);
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<DomainRegistration>();
        while (await reader.ReadAsync(ct)) result.Add(Read(reader));
        return result;
    }

    public async Task<DomainResult> RegisterAsync(MembershipActor actor, Guid id, string name, string token, CancellationToken ct,
        Guid? serviceId = null)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await LockActorAsync(scope, actor, ct)) return new(DomainStatus.Forbidden);
        switch (await ServiceAreas.StateAsync(scope, actor.TenantId, serviceId, ct))
        {
            case ServiceAreaState.Unknown: return new(DomainStatus.NotFound);
            case ServiceAreaState.Archived: return new(DomainStatus.Conflict, Reason: DomainReason.ServiceArchived);
        }
        await using var count = new NpgsqlCommand("SELECT count(*) FROM email_domains WHERE tenant_id = @tenant AND NOT retired", scope.Connection, scope.Transaction);
        count.Parameters.AddWithValue("tenant", actor.TenantId);
        if ((long)(await count.ExecuteScalarAsync(ct))! >= 100) return new(DomainStatus.Conflict, Reason: DomainReason.LimitReached);
        // Bound retained identities as well as current registrations until retention is implemented.
        await using var total = new NpgsqlCommand("SELECT count(*) FROM email_domains WHERE tenant_id = @tenant", scope.Connection, scope.Transaction);
        total.Parameters.AddWithValue("tenant", actor.TenantId);
        if ((long)(await total.ExecuteScalarAsync(ct))! >= 1000) return new(DomainStatus.Conflict, Reason: DomainReason.LimitReached);
        await using var insert = new NpgsqlCommand("""
            INSERT INTO email_domains(tenant_id, id, name, txt_value, service_id)
            VALUES (@tenant, @id, @name, @token, @service)
            ON CONFLICT (tenant_id, name) WHERE NOT retired DO NOTHING
            """, scope.Connection, scope.Transaction);
        insert.Parameters.AddWithValue("service", NpgsqlDbType.Uuid, (object?)serviceId ?? DBNull.Value);
        insert.Parameters.AddWithValue("tenant", actor.TenantId);
        insert.Parameters.AddWithValue("id", id);
        insert.Parameters.AddWithValue("name", name);
        insert.Parameters.AddWithValue("token", token);
        if (await insert.ExecuteNonQueryAsync(ct) != 1) return new(DomainStatus.Conflict, Reason: DomainReason.AlreadyExists);
        await AuditAsync(scope, actor, id, "domain.registered", ct);
        var registered = (await ReadDiagnosticsAsync(scope, actor.TenantId, id, ct))!.Domain;
        await scope.Transaction.CommitAsync(ct);
        return new(DomainStatus.Success, registered);
    }

    public async Task<(DomainStatus Status, DomainVerification? Attempt)> BeginVerificationAsync(MembershipActor actor, Guid id, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await LockActorAsync(scope, actor, ct)) return (DomainStatus.Forbidden, null);
        var state = await StateAsync(scope, actor.TenantId, id, ct);
        if (state is null) return (DomainStatus.NotFound, null);
        if (!state.Value.Enabled) return (DomainStatus.Conflict, null);
        if (!await ReserveQueriesAsync(scope, actor.TenantId, 1, ct)) return (DomainStatus.Throttled, null);
        await using var command = new NpgsqlCommand(
            $"UPDATE email_domains SET verification_version = verification_version + 1, lease_id = NULL, lease_until = NULL, next_check_at = statement_timestamp() + interval '15 minutes' WHERE tenant_id = @tenant AND id = @id AND enabled AND NOT retired RETURNING {Columns}, verification_version",
            scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("tenant", actor.TenantId);
        command.Parameters.AddWithValue("id", id);
        DomainVerification attempt;
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return (DomainStatus.NotFound, null);
            attempt = new(Read(reader), reader.GetInt64(9));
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
                verified_until = CASE WHEN @matched THEN statement_timestamp() + interval '24 hours' ELSE NULL END,
                next_check_at = statement_timestamp() + CASE WHEN @matched THEN interval '12 hours' ELSE interval '1 hour' END
            WHERE tenant_id = @tenant AND id = @id AND enabled AND NOT retired AND verification_version = @version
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
            if (!await reader.ReadAsync(ct)) return new(DomainStatus.Conflict, Reason: DomainReason.VersionConflict);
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

    public async Task<DomainStatus> SetEnabledAsync(MembershipActor actor, Guid id, bool enabled, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await LockActorAsync(scope, actor, ct)) return DomainStatus.Forbidden;
        var state = await StateAsync(scope, actor.TenantId, id, ct);
        if (state is null) return DomainStatus.NotFound;
        if (state.Value.Enabled == enabled) return DomainStatus.Success;
        await using var update = new NpgsqlCommand("""
            UPDATE email_domains SET enabled = @enabled, verified_until = NULL,
                verification_version = verification_version + 1, lease_id = NULL, lease_until = NULL, next_check_at = statement_timestamp()
            WHERE tenant_id = @tenant AND id = @id AND NOT retired
            """, scope.Connection, scope.Transaction);
        update.Parameters.AddWithValue("tenant", actor.TenantId);
        update.Parameters.AddWithValue("id", id);
        update.Parameters.AddWithValue("enabled", enabled);
        await update.ExecuteNonQueryAsync(ct);
        await AuditAsync(scope, actor, id, enabled ? "domain.enabled" : "domain.disabled", ct);
        await scope.Transaction.CommitAsync(ct);
        return DomainStatus.Success;
    }

    public async Task<DomainStatus> ReleaseAsync(MembershipActor actor, Guid id, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await LockActorAsync(scope, actor, ct)) return DomainStatus.Forbidden;
        var state = await StateAsync(scope, actor.TenantId, id, ct);
        if (state is null) return DomainStatus.NotFound;
        await using var update = new NpgsqlCommand("""
            UPDATE email_domains SET enabled = false, claimed = false, verified_until = NULL,
                retired = true, verification_version = verification_version + 1, lease_id = NULL, lease_until = NULL, next_check_at = statement_timestamp()
            WHERE tenant_id = @tenant AND id = @id AND NOT retired
            """, scope.Connection, scope.Transaction);
        update.Parameters.AddWithValue("tenant", actor.TenantId);
        update.Parameters.AddWithValue("id", id);
        // Mailboxes or aliases at the domain keep it (008-FR-011).
        try { await update.ExecuteNonQueryAsync(ct); }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.RestrictViolation) { return DomainStatus.InUse; }
        await AuditAsync(scope, actor, id, "domain.released", ct);
        await scope.Transaction.CommitAsync(ct);
        return DomainStatus.Success;
    }

    public async Task<(DomainStatus Status, DomainVerification? Attempt)> BeginDiagnosticsAsync(MembershipActor actor, Guid id, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await LockActorAsync(scope, actor, ct)) return (DomainStatus.Forbidden, null);
        var attempt = await ReadDiagnosticsAsync(scope, actor.TenantId, id, ct);
        if (attempt is null) return (DomainStatus.NotFound, null);
        if (!attempt.Domain.Verified || !attempt.Domain.Claimed) return (DomainStatus.Conflict, null);
        if (!await ReserveQueriesAsync(scope, actor.TenantId, 2, ct)) return (DomainStatus.Throttled, null);
        await scope.Transaction.CommitAsync(ct);
        return (DomainStatus.Success, attempt);
    }

    public async Task<DomainStatus> CheckDiagnosticsAsync(MembershipActor actor, DomainVerification attempt, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await LockActorAsync(scope, actor, ct)) return DomainStatus.Forbidden;
        var current = await ReadDiagnosticsAsync(scope, actor.TenantId, attempt.Domain.Id, ct);
        return current is not null && current.Domain.Verified && current.Domain.Claimed && current.Version == attempt.Version
            ? DomainStatus.Success : DomainStatus.Conflict;
    }

    internal static async Task<DomainVerification?> ReadDiagnosticsAsync(TenantTransaction scope, Guid tenantId, Guid id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns}, verification_version FROM email_domains WHERE tenant_id = @tenant AND id = @id AND NOT retired FOR UPDATE",
            scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(Read(reader), reader.GetInt64(9)) : null;
    }

    internal static async Task<bool> ReserveQueriesAsync(TenantTransaction scope, Guid tenantId, int count, CancellationToken ct)
    {
        // Both reservations are part of the caller's transaction; any denial rolls back the entire batch.
        for (var i = 0; i < count; i++)
        {
            await using var reserve = new NpgsqlCommand("""
                INSERT INTO email_domain_query_windows(tenant_id, started_at, attempts)
                VALUES (@tenant, statement_timestamp(), 1)
                ON CONFLICT (tenant_id) DO UPDATE SET
                    started_at = CASE WHEN email_domain_query_windows.started_at <= statement_timestamp() - interval '1 minute'
                        THEN statement_timestamp() ELSE email_domain_query_windows.started_at END,
                    attempts = CASE WHEN email_domain_query_windows.started_at <= statement_timestamp() - interval '1 minute'
                        THEN 1 ELSE email_domain_query_windows.attempts + 1 END
                WHERE email_domain_query_windows.started_at <= statement_timestamp() - interval '1 minute'
                    OR email_domain_query_windows.attempts < 10
                RETURNING attempts
                """, scope.Connection, scope.Transaction);
            reserve.Parameters.AddWithValue("tenant", tenantId);
            if (await reserve.ExecuteScalarAsync(ct) is null) return false;
            await using var global = new NpgsqlCommand("SELECT rystem_dns_reserve_manual()", scope.Connection, scope.Transaction);
            if (await global.ExecuteScalarAsync(ct) is not true) return false;
        }
        return true;
    }

    private static async Task<(bool Enabled, bool Claimed)?> StateAsync(TenantTransaction scope, Guid tenantId, Guid id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "SELECT enabled, claimed FROM email_domains WHERE tenant_id = @tenant AND id = @id AND NOT retired FOR UPDATE",
            scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? (reader.GetBoolean(0), reader.GetBoolean(1)) : null;
    }

    internal static async Task<bool> LockActorAsync(TenantTransaction scope, MembershipActor actor, CancellationToken ct)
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
        reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5), reader.GetBoolean(6), reader.GetBoolean(7),
        ServiceId: reader.GetGuid(8));
}
