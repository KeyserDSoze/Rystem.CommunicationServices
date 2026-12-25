using Npgsql;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class PostgresDnsRefreshStore(NpgsqlDataSource dataSource)
    : IDomainRefreshStore, IDkimRefreshStore, IReadinessRefreshStore, IAsyncDisposable
{
    // Ownership transfers to the store; callers must not share this pool.
    private readonly NpgsqlDataSource source = dataSource ?? throw new ArgumentNullException(nameof(dataSource));

    public PostgresDnsRefreshStore(string connectionString) : this(NpgsqlDataSource.Create(connectionString)) { }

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
            throw new InvalidOperationException("DNS worker must use a distinct role in the same database/schema.");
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
                AND (SELECT count(*) = 6 AND COALESCE(bool_and(p.prosecdef
                    AND NOT pg_has_role(current_user, p.proowner, 'MEMBER')
                    AND has_function_privilege(current_user, p.oid, 'EXECUTE')), false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                    WHERE n.nspname = current_schema() AND p.proname IN ('rystem_dns_claim','rystem_dns_complete','rystem_dns_dkim_claim','rystem_dns_dkim_complete',
                        'rystem_dns_readiness_claim','rystem_dns_readiness_complete'))
                AND NOT EXISTS (
                    SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                    WHERE n.nspname = current_schema() AND p.proname NOT IN ('rystem_dns_claim','rystem_dns_complete','rystem_dns_dkim_claim','rystem_dns_dkim_complete',
                        'rystem_dns_readiness_claim','rystem_dns_readiness_complete')
                        AND has_function_privilege(current_user, p.oid, 'EXECUTE'))
            FROM pg_roles r WHERE r.rolname = current_user
            """, connection);
        if (await command.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("DNS worker requires only the six restricted refresh functions and no table privileges.");
    }

    public async Task<DomainRefreshLease?> ClaimAsync(CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT * FROM rystem_dns_claim()");
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
            reader.GetString(3), reader.GetGuid(4), reader.GetInt64(5)) : null;
    }

    public async Task<bool> CompleteAsync(DomainRefreshLease lease, DnsRefreshOutcome outcome, CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT rystem_dns_complete(@tenant,@id,@lease,@version,@outcome)");
        command.Parameters.AddWithValue("tenant", lease.TenantId);
        command.Parameters.AddWithValue("id", lease.DomainId);
        command.Parameters.AddWithValue("lease", lease.LeaseId);
        command.Parameters.AddWithValue("version", lease.Version);
        command.Parameters.AddWithValue("outcome", (int)outcome);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    public async Task<DkimRefreshLease?> ClaimDkimAsync(CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT * FROM rystem_dns_dkim_claim()");
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(new(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
            reader.GetString(3)), reader.GetString(4)), reader.GetInt64(5), reader.GetInt64(6)) : null;
    }

    public async Task<bool> CompleteDkimAsync(DkimRefreshLease lease, DnsRefreshOutcome outcome, CancellationToken ct)
    {
        var identity = lease.Key.Identity;
        await using var command = source.CreateCommand("SELECT rystem_dns_dkim_complete(@tenant,@domain,@key,@dv,@pv,@outcome)");
        command.Parameters.AddWithValue("tenant", identity.TenantId);
        command.Parameters.AddWithValue("domain", identity.DomainId);
        command.Parameters.AddWithValue("key", identity.KeyId);
        command.Parameters.AddWithValue("dv", lease.DomainVersion);
        command.Parameters.AddWithValue("pv", lease.PublicationVersion);
        command.Parameters.AddWithValue("outcome", (int)outcome);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    public async Task<ReadinessLease?> ClaimReadinessAsync(CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT * FROM rystem_dns_readiness_claim()");
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetGuid(3),
                new(reader.GetString(4), reader.GetString(5), reader.GetString(6)))
            : null;
    }

    public async Task<bool> CompleteReadinessAsync(ReadinessLease lease, IReadOnlyList<string> missing, CancellationToken ct)
    {
        await using var command = source.CreateCommand("SELECT rystem_dns_readiness_complete(@tenant,@domain,@lease,@missing)");
        command.Parameters.AddWithValue("tenant", lease.TenantId);
        command.Parameters.AddWithValue("domain", lease.DomainId);
        command.Parameters.AddWithValue("lease", lease.LeaseId);
        command.Parameters.AddWithValue("missing", missing.ToArray());
        return await command.ExecuteScalarAsync(ct) is true;
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();
}
