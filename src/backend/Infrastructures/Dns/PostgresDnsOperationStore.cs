using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;

namespace Rystem.CommunicationServices.Infrastructures.Dns;

internal static class DnsJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    public static T Read<T>(string value) => JsonSerializer.Deserialize<T>(value, Options)!;
    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static string Code<T>(T value) where T : struct, Enum => JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString());
    public static T Parse<T>(string value) where T : struct, Enum => Enum.Parse<T>(value.Replace("_", ""), true);
}

public sealed class PostgresDnsOperationStore(TenantDatabase database) : IDnsOperationStore, IDnsDriftStore
{
    public async Task<(DomainStatus Status, DnsDriftReport? Report)> ReadDriftAsync(MembershipActor actor, Guid domainId,
        CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return (DomainStatus.Forbidden, null);
        if (await PostgresDomainRegistrationStore.ReadDiagnosticsAsync(scope, actor.TenantId, domainId, ct) is null)
            return (DomainStatus.NotFound, null);
        var findings = new List<DnsDriftFinding>();
        // A finding about a record published or removed since is out of date until the next comparison.
        await using (var command = Command(scope, """
            SELECT v.name, v.type, v.state, v.observed, v.since, v.checked_at FROM email_dns_observations v
            WHERE v.tenant_id = @tenant AND v.domain_id = @domain AND v.state <> 'ok'
                AND EXISTS (SELECT 1 FROM email_dns_owned_values o WHERE o.tenant_id = v.tenant_id AND o.domain_id = v.domain_id
                    AND lower(o.zone_resource) = v.zone_resource AND o.name = v.name AND o.type = v.type)
                AND NOT EXISTS (SELECT 1 FROM email_dns_operations p, jsonb_array_elements(p.results) r
                    WHERE p.tenant_id = v.tenant_id AND p.domain_id = v.domain_id AND p.completed_at > v.checked_at
                        AND r.value->>'state' = 'Applied' AND r.value->>'name' = v.name AND r.value->>'type' = v.type)
            ORDER BY v.name, v.type LIMIT 50
            """, actor.TenantId))
        {
            command.Parameters.AddWithValue("domain", domainId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                findings.Add(new(reader.GetString(0), Enum.Parse<DnsRecordType>(reader.GetString(1)),
                    DnsJson.Parse<DnsDriftState>(reader.GetString(2)), DnsJson.Read<string[]>(reader.GetString(3)),
                    reader.GetFieldValue<DateTimeOffset>(4), reader.GetFieldValue<DateTimeOffset>(5)));
        }
        DnsProviderStatus? failure = null;
        DateTimeOffset? checkedAt = null;
        await using (var command = Command(scope, """
            SELECT c.result, c.checked_at FROM email_dns_drift_checks c
            WHERE c.tenant_id = @tenant AND c.domain_id = @domain AND c.checked_at IS NOT NULL
                AND EXISTS (SELECT 1 FROM email_dns_owned_values o WHERE o.tenant_id = c.tenant_id AND o.domain_id = c.domain_id
                    AND lower(o.zone_resource) = c.zone_resource)
            ORDER BY c.checked_at DESC LIMIT 1
            """, actor.TenantId))
        {
            command.Parameters.AddWithValue("domain", domainId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                var result = DnsJson.Parse<DnsProviderStatus>(reader.GetString(0));
                failure = result == DnsProviderStatus.Success ? null : result;
                checkedAt = reader.GetFieldValue<DateTimeOffset>(1);
            }
        }
        await scope.Transaction.CommitAsync(ct);
        return (DomainStatus.Success, new(findings, failure, checkedAt));
    }

    private const string OperationSelect = """
        SELECT o.id, o.plan_id, o.domain_id, o.connection_id, o.state, o.results, o.created_at, o.completed_at, p.rollback_of
        FROM email_dns_operations o JOIN email_dns_plans p ON p.tenant_id = o.tenant_id AND p.id = o.plan_id

        """;

    public async Task<IReadOnlyList<DnsOwnedValue>> ReadOwnedAsync(Guid tenantId, Guid domainId, string zoneResource,
        CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(tenantId, ct);
        var owned = new List<DnsOwnedValue>();
        await using (var command = Command(scope, """
            SELECT name, type, value FROM email_dns_owned_values
            WHERE tenant_id = @tenant AND domain_id = @domain AND lower(zone_resource) = lower(@resource) LIMIT 500
            """, tenantId))
        {
            command.Parameters.AddWithValue("domain", domainId);
            command.Parameters.AddWithValue("resource", zoneResource);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                owned.Add(new(reader.GetString(0), Enum.Parse<DnsRecordType>(reader.GetString(1)), reader.GetString(2)));
        }
        await scope.Transaction.CommitAsync(ct);
        return owned;
    }

    public async Task<(DomainStatus Status, DnsPlan? Plan)> SavePlanAsync(MembershipActor actor, Guid domainId, Guid connectionId,
        IReadOnlyList<DnsPlannedChange> changes, DnsPlanBlock? blocked, Guid? rollbackOf, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return (DomainStatus.Forbidden, null);
        var id = Guid.NewGuid();
        DnsPlan plan;
        await using (var insert = Command(scope, """
            INSERT INTO email_dns_plans(tenant_id, id, domain_id, connection_id, actor_administrator_id, changes, blocked_reason,
                created_at, expires_at, rollback_of)
            VALUES (@tenant, @id, @domain, @connection, @actor, @changes, @blocked, statement_timestamp(),
                statement_timestamp() + interval '10 minutes', @rollback)
            RETURNING created_at, expires_at
            """, actor.TenantId))
        {
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("domain", domainId);
            insert.Parameters.AddWithValue("connection", connectionId);
            insert.Parameters.AddWithValue("actor", actor.AdministratorId);
            insert.Parameters.AddWithValue("changes", NpgsqlDbType.Jsonb, DnsJson.Write(changes));
            insert.Parameters.AddWithValue("blocked", NpgsqlDbType.Text,
                blocked is { } reason ? DnsJson.Code(reason) : DBNull.Value);
            insert.Parameters.AddWithValue("rollback", NpgsqlDbType.Uuid, (object?)rollbackOf ?? DBNull.Value);
            await using var reader = await insert.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            plan = new(actor.TenantId, id, domainId, connectionId, changes, blocked, reader.GetFieldValue<DateTimeOffset>(0),
                reader.GetFieldValue<DateTimeOffset>(1), rollbackOf);
        }
        await scope.Transaction.CommitAsync(ct);
        return (DomainStatus.Success, plan);
    }

    public async Task<(DomainStatus Status, DnsPlan? Plan, DnsOperation? Operation)> ReadPlanAsync(MembershipActor actor,
        Guid domainId, Guid planId, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return (DomainStatus.Forbidden, null, null);
        var plan = await FindPlanAsync(scope, actor.TenantId, domainId, planId, ct);
        if (plan is null) return (DomainStatus.NotFound, null, null);
        var operation = await FindByPlanAsync(scope, actor.TenantId, planId, ct);
        await scope.Transaction.CommitAsync(ct);
        return (DomainStatus.Success, plan.Value.Plan, operation);
    }

    public async Task<(DnsSubmitStatus Status, DnsOperation? Operation)> SubmitAsync(MembershipActor actor, Guid domainId,
        Guid planId, IReadOnlyList<Guid> changeIds, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return (DnsSubmitStatus.Forbidden, null);
        if (await FindPlanAsync(scope, actor.TenantId, domainId, planId, ct) is not { } found) return (DnsSubmitStatus.NotFound, null);
        if (await FindByPlanAsync(scope, actor.TenantId, planId, ct) is { } existing) return (DnsSubmitStatus.Existing, existing);
        if (found.Expired) return (DnsSubmitStatus.Expired, null);
        var created = false;
        await using (var insert = Command(scope, """
            INSERT INTO email_dns_operations(tenant_id, id, plan_id, domain_id, connection_id, actor_administrator_id, change_ids, state)
            VALUES (@tenant, @id, @plan, @domain, @connection, @actor, @changes, 'pending')
            ON CONFLICT (tenant_id, plan_id) DO NOTHING
            """, actor.TenantId))
        {
            insert.Parameters.AddWithValue("id", Guid.NewGuid());
            insert.Parameters.AddWithValue("plan", planId);
            insert.Parameters.AddWithValue("domain", domainId);
            insert.Parameters.AddWithValue("connection", found.Plan.ConnectionId);
            insert.Parameters.AddWithValue("actor", actor.AdministratorId);
            insert.Parameters.AddWithValue("changes", changeIds.ToArray());
            created = await insert.ExecuteNonQueryAsync(ct) == 1;
        }
        var operation = await FindByPlanAsync(scope, actor.TenantId, planId, ct);
        if (created)
        {
            await using var audit = Command(scope, """
                INSERT INTO email_dns_audit(tenant_id, subject_id, actor_tenant_id, actor_administrator_id, action)
                VALUES (@tenant, @plan, @tenant, @actor, @action)
                """, actor.TenantId);
            audit.Parameters.AddWithValue("action", found.Plan.RollbackOf is null ? "plan.applied" : "plan.rollback_applied");
            audit.Parameters.AddWithValue("plan", planId);
            audit.Parameters.AddWithValue("actor", actor.AdministratorId);
            await audit.ExecuteNonQueryAsync(ct);
        }
        await scope.Transaction.CommitAsync(ct);
        return (created ? DnsSubmitStatus.Accepted : DnsSubmitStatus.Existing, operation);
    }

    public async Task<(DomainStatus Status, IReadOnlyList<DnsOperation>? Operations)> ListAsync(MembershipActor actor,
        Guid domainId, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return (DomainStatus.Forbidden, null);
        if (await PostgresDomainRegistrationStore.ReadDiagnosticsAsync(scope, actor.TenantId, domainId, ct) is null)
            return (DomainStatus.NotFound, null);
        var operations = new List<DnsOperation>();
        await using (var command = Command(scope, OperationSelect +
            "WHERE o.tenant_id = @tenant AND o.domain_id = @domain ORDER BY o.created_at DESC, o.id LIMIT 20", actor.TenantId))
        {
            command.Parameters.AddWithValue("domain", domainId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) operations.Add(Operation(reader));
        }
        await scope.Transaction.CommitAsync(ct);
        return (DomainStatus.Success, operations);
    }

    public async Task<(DomainStatus Status, DnsOperation? Operation, IReadOnlyList<DnsPlannedChange>? Changes)> ReadOperationAsync(
        MembershipActor actor, Guid domainId, Guid operationId, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return (DomainStatus.Forbidden, null, null);
        DnsOperation? operation = null;
        await using (var command = Command(scope,
            OperationSelect + "WHERE o.tenant_id = @tenant AND o.domain_id = @domain AND o.id = @id", actor.TenantId))
        {
            command.Parameters.AddWithValue("domain", domainId);
            command.Parameters.AddWithValue("id", operationId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct)) operation = Operation(reader);
        }
        if (operation is null || await FindPlanAsync(scope, actor.TenantId, domainId, operation.PlanId, ct) is not { } found)
            return (DomainStatus.NotFound, null, null);
        await scope.Transaction.CommitAsync(ct);
        return (DomainStatus.Success, operation, found.Plan.Changes);
    }

    private static async Task<(DnsPlan Plan, bool Expired)?> FindPlanAsync(TenantTransaction scope, Guid tenant, Guid domainId,
        Guid planId, CancellationToken ct)
    {
        await using var command = Command(scope, """
            SELECT connection_id, changes, blocked_reason, created_at, expires_at, expires_at <= clock_timestamp(), rollback_of
            FROM email_dns_plans WHERE tenant_id = @tenant AND domain_id = @domain AND id = @id
            """, tenant);
        command.Parameters.AddWithValue("domain", domainId);
        command.Parameters.AddWithValue("id", planId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return (new(tenant, planId, domainId, reader.GetGuid(0), DnsJson.Read<DnsPlannedChange[]>(reader.GetString(1)),
            reader.IsDBNull(2) ? null : DnsJson.Parse<DnsPlanBlock>(reader.GetString(2)), reader.GetFieldValue<DateTimeOffset>(3),
            reader.GetFieldValue<DateTimeOffset>(4), reader.IsDBNull(6) ? null : reader.GetGuid(6)), reader.GetBoolean(5));
    }

    private static async Task<DnsOperation?> FindByPlanAsync(TenantTransaction scope, Guid tenant, Guid planId, CancellationToken ct)
    {
        await using var command = Command(scope, OperationSelect + "WHERE o.tenant_id = @tenant AND o.plan_id = @plan", tenant);
        command.Parameters.AddWithValue("plan", planId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Operation(reader) : null;
    }

    private static DnsOperation Operation(NpgsqlDataReader reader) => new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
        reader.GetGuid(3), DnsJson.Parse<DnsOperationState>(reader.GetString(4)), DnsJson.Read<DnsChangeOutcome[]>(reader.GetString(5)),
        reader.GetFieldValue<DateTimeOffset>(6), reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7),
        reader.IsDBNull(8) ? null : reader.GetGuid(8));

    private static NpgsqlCommand Command(TenantTransaction scope, string sql, Guid tenant)
    {
        var command = new NpgsqlCommand(sql, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("tenant", tenant);
        return command;
    }
}

/// <summary>The provisioning worker's only access: security-definer functions on a dedicated role.</summary>
public sealed class PostgresDnsOperationQueue(NpgsqlDataSource dataSource) : IDnsOperationQueue, IDnsDriftQueue, IAsyncDisposable
{
    // Ownership transfers to the queue; callers must not share this pool.
    private readonly NpgsqlDataSource source = dataSource ?? throw new ArgumentNullException(nameof(dataSource));

    public async Task ValidateAsync(NpgsqlDataSource authSource, TenantDatabase tenant, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var auth = await authSource.OpenConnectionAsync(ct);
        var identity = await RuntimeDatabaseGuard.IdentityAsync(connection, ct);
        var authIdentity = await RuntimeDatabaseGuard.IdentityAsync(auth, ct);
        var scoped = await tenant.IdentityAsync(ct);
        if (identity.Role == authIdentity.Role || identity.Role == scoped.Role ||
            identity.Database != authIdentity.Database || identity.Schema != authIdentity.Schema ||
            identity.Database != scoped.Database || identity.Schema != scoped.Schema)
            throw new InvalidOperationException("DNS provisioning must use a distinct role in the same database/schema.");
        await using var command = new NpgsqlCommand("""
            SELECT NOT (r.rolsuper OR r.rolbypassrls OR r.rolcreaterole OR r.rolcreatedb)
                AND NOT has_schema_privilege(current_user, current_schema(), 'CREATE')
                AND NOT EXISTS (SELECT 1 FROM pg_auth_members m WHERE m.member = r.oid)
                AND NOT EXISTS (
                    SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname = current_schema() AND c.relkind IN ('r','p','v','m','f')
                    AND (pg_has_role(current_user, c.relowner, 'MEMBER')
                        OR has_table_privilege(current_user, c.oid, 'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
                        OR has_any_column_privilege(current_user, c.oid, 'SELECT,INSERT,UPDATE,REFERENCES')))
                AND (SELECT count(*) = 4 AND COALESCE(bool_and(p.prosecdef
                    AND NOT pg_has_role(current_user, p.proowner, 'MEMBER')
                    AND has_function_privilege(current_user, p.oid, 'EXECUTE')), false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                    WHERE n.nspname = current_schema() AND p.proname IN ('rystem_dns_provision_claim','rystem_dns_provision_complete',
                        'rystem_dns_drift_claim','rystem_dns_drift_complete'))
                AND NOT EXISTS (
                    SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                    WHERE n.nspname = current_schema() AND p.proname NOT IN ('rystem_dns_provision_claim','rystem_dns_provision_complete',
                        'rystem_dns_drift_claim','rystem_dns_drift_complete')
                        AND has_function_privilege(current_user, p.oid, 'EXECUTE'))
            FROM pg_roles r WHERE r.rolname = current_user
            """, connection);
        if (await command.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("DNS provisioning requires only its four restricted functions and no table privileges.");
    }

    public async Task<DnsOperationClaim?> ClaimAsync(CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT * FROM rystem_dns_provision_claim()");
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var tenant = reader.GetGuid(0);
        return new(tenant, reader.GetGuid(1), reader.GetGuid(2), reader.GetBoolean(3), reader.GetString(4), reader.GetBoolean(5),
            reader.GetBoolean(6), Connection(reader, tenant, 7), reader.GetBoolean(18),
            DnsJson.Read<DnsPlannedChange[]>(reader.GetString(19)));
    }

    // Eleven columns, from provider to connection status, as both claims return them.
    private static DnsStoredConnection Connection(NpgsqlDataReader reader, Guid tenant, int first)
    {
        var connection = new DnsConnection(tenant, reader.GetGuid(first + 2), (DnsProviderKind)reader.GetInt16(first),
            (DnsCredentialKind)reader.GetInt16(first + 1), reader.GetString(first + 3), reader.GetString(first + 4),
            reader.GetFieldValue<string[]>(first + 5).Select(x => Enum.Parse<DnsRecordType>(x, true)).ToArray(),
            reader.IsDBNull(first + 6) ? null : reader.GetGuid(first + 6), reader.IsDBNull(first + 7) ? null : reader.GetGuid(first + 7),
            DnsJson.Parse<DnsConnectionStatus>(reader.GetString(first + 10)), null, null, default, null);
        return new(connection, reader.IsDBNull(first + 8) ? null
            : new ProtectedCredential(reader.GetString(first + 8), reader.GetFieldValue<byte[]>(first + 9)));
    }

    public async Task<DnsDriftClaim?> ClaimDriftAsync(CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT * FROM rystem_dns_drift_claim()");
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var tenant = reader.GetGuid(0);
        return new(tenant, reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3), Connection(reader, tenant, 4),
            reader.GetBoolean(15), DnsJson.Read<DnsOwnedValue[]>(reader.GetString(16)));
    }

    public async Task<bool> CompleteDriftAsync(DnsDriftClaim claim, DnsProviderStatus result,
        IReadOnlyList<DnsDriftObservation> observations, CancellationToken ct)
    {
        await using var command = source.CreateCommand(
            "SELECT rystem_dns_drift_complete(@tenant, @domain, @zone, @lease, @result, @observations)");
        command.Parameters.AddWithValue("tenant", claim.TenantId);
        command.Parameters.AddWithValue("domain", claim.DomainId);
        command.Parameters.AddWithValue("zone", claim.Connection.Connection.ZoneResource);
        command.Parameters.AddWithValue("lease", claim.LeaseId);
        command.Parameters.AddWithValue("result", DnsJson.Code(result));
        command.Parameters.AddWithValue("observations", NpgsqlDbType.Jsonb, DnsJson.Write(observations.Select(x => new
        {
            x.Name,
            Type = x.Type.ToString(),
            State = x.Check.State is { } state ? DnsJson.Code(state) : null,
            x.Check.Observed
        })));
        return await command.ExecuteScalarAsync(ct) is true;
    }

    public async Task<bool> CompleteAsync(DnsOperationClaim claim, DnsOperationState state,
        IReadOnlyList<DnsChangeOutcome> results, CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT rystem_dns_provision_complete(@tenant, @operation, @lease, @state, @results)");
        command.Parameters.AddWithValue("tenant", claim.TenantId);
        command.Parameters.AddWithValue("operation", claim.OperationId);
        command.Parameters.AddWithValue("lease", claim.LeaseId);
        command.Parameters.AddWithValue("state", DnsJson.Code(state));
        command.Parameters.AddWithValue("results", NpgsqlDbType.Jsonb, DnsJson.Write(results));
        return await command.ExecuteScalarAsync(ct) is true;
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();
}
