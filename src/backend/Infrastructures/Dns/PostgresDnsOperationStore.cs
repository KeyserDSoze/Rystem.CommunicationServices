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

public sealed class PostgresDnsOperationStore(TenantDatabase database) : IDnsOperationStore
{
    private const string OperationColumns = "o.id, o.plan_id, o.domain_id, o.connection_id, o.state, o.results, o.created_at, o.completed_at";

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
        IReadOnlyList<DnsPlannedChange> changes, DnsPlanBlock? blocked, CancellationToken ct)
    {
        await using var scope = await database.OpenAsync(actor.TenantId, ct);
        if (!await PostgresDomainRegistrationStore.LockActorAsync(scope, actor, ct)) return (DomainStatus.Forbidden, null);
        var id = Guid.NewGuid();
        DnsPlan plan;
        await using (var insert = Command(scope, """
            INSERT INTO email_dns_plans(tenant_id, id, domain_id, connection_id, actor_administrator_id, changes, blocked_reason,
                created_at, expires_at)
            VALUES (@tenant, @id, @domain, @connection, @actor, @changes, @blocked, statement_timestamp(),
                statement_timestamp() + interval '10 minutes')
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
            await using var reader = await insert.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            plan = new(actor.TenantId, id, domainId, connectionId, changes, blocked, reader.GetFieldValue<DateTimeOffset>(0),
                reader.GetFieldValue<DateTimeOffset>(1));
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
                VALUES (@tenant, @plan, @tenant, @actor, 'plan.applied')
                """, actor.TenantId);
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
        await using (var command = Command(scope, $"SELECT {OperationColumns} FROM email_dns_operations o " +
            "WHERE o.tenant_id = @tenant AND o.domain_id = @domain ORDER BY o.created_at DESC, o.id LIMIT 20", actor.TenantId))
        {
            command.Parameters.AddWithValue("domain", domainId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) operations.Add(Operation(reader));
        }
        await scope.Transaction.CommitAsync(ct);
        return (DomainStatus.Success, operations);
    }

    private static async Task<(DnsPlan Plan, bool Expired)?> FindPlanAsync(TenantTransaction scope, Guid tenant, Guid domainId,
        Guid planId, CancellationToken ct)
    {
        await using var command = Command(scope, """
            SELECT connection_id, changes, blocked_reason, created_at, expires_at, expires_at <= clock_timestamp()
            FROM email_dns_plans WHERE tenant_id = @tenant AND domain_id = @domain AND id = @id
            """, tenant);
        command.Parameters.AddWithValue("domain", domainId);
        command.Parameters.AddWithValue("id", planId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return (new(tenant, planId, domainId, reader.GetGuid(0), DnsJson.Read<DnsPlannedChange[]>(reader.GetString(1)),
            reader.IsDBNull(2) ? null : DnsJson.Parse<DnsPlanBlock>(reader.GetString(2)), reader.GetFieldValue<DateTimeOffset>(3),
            reader.GetFieldValue<DateTimeOffset>(4)), reader.GetBoolean(5));
    }

    private static async Task<DnsOperation?> FindByPlanAsync(TenantTransaction scope, Guid tenant, Guid planId, CancellationToken ct)
    {
        await using var command = Command(scope,
            $"SELECT {OperationColumns} FROM email_dns_operations o WHERE o.tenant_id = @tenant AND o.plan_id = @plan", tenant);
        command.Parameters.AddWithValue("plan", planId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Operation(reader) : null;
    }

    private static DnsOperation Operation(NpgsqlDataReader reader) => new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
        reader.GetGuid(3), DnsJson.Parse<DnsOperationState>(reader.GetString(4)), DnsJson.Read<DnsChangeOutcome[]>(reader.GetString(5)),
        reader.GetFieldValue<DateTimeOffset>(6), reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7));

    private static NpgsqlCommand Command(TenantTransaction scope, string sql, Guid tenant)
    {
        var command = new NpgsqlCommand(sql, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("tenant", tenant);
        return command;
    }
}

/// <summary>The provisioning worker's only access: two security-definer functions on a dedicated role.</summary>
public sealed class PostgresDnsOperationQueue(NpgsqlDataSource dataSource) : IDnsOperationQueue, IAsyncDisposable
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
                AND (SELECT count(*) = 2 AND COALESCE(bool_and(p.prosecdef
                    AND NOT pg_has_role(current_user, p.proowner, 'MEMBER')
                    AND has_function_privilege(current_user, p.oid, 'EXECUTE')), false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                    WHERE n.nspname = current_schema() AND p.proname IN ('rystem_dns_provision_claim','rystem_dns_provision_complete'))
                AND NOT EXISTS (
                    SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                    WHERE n.nspname = current_schema() AND p.proname NOT IN ('rystem_dns_provision_claim','rystem_dns_provision_complete')
                        AND has_function_privilege(current_user, p.oid, 'EXECUTE'))
            FROM pg_roles r WHERE r.rolname = current_user
            """, connection);
        if (await command.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("DNS provisioning requires only its two restricted functions and no table privileges.");
    }

    public async Task<DnsOperationClaim?> ClaimAsync(CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT * FROM rystem_dns_provision_claim()");
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var tenant = reader.GetGuid(0);
        var credential = (DnsCredentialKind)reader.GetInt16(8);
        var connection = new DnsConnection(tenant, reader.GetGuid(9), (DnsProviderKind)reader.GetInt16(7), credential,
            reader.GetString(10), reader.GetString(11),
            reader.GetFieldValue<string[]>(12).Select(x => Enum.Parse<DnsRecordType>(x, true)).ToArray(),
            reader.IsDBNull(13) ? null : reader.GetGuid(13), reader.IsDBNull(14) ? null : reader.GetGuid(14),
            DnsJson.Parse<DnsConnectionStatus>(reader.GetString(17)), null, null, default, null);
        var secret = reader.IsDBNull(15) ? null : new ProtectedCredential(reader.GetString(15), reader.GetFieldValue<byte[]>(16));
        return new(tenant, reader.GetGuid(1), reader.GetGuid(2), reader.GetBoolean(3), reader.GetString(4), reader.GetBoolean(5),
            reader.GetBoolean(6), new(connection, secret), reader.GetBoolean(18), DnsJson.Read<DnsPlannedChange[]>(reader.GetString(19)));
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
