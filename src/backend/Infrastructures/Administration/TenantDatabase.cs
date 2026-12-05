using Npgsql;

namespace Rystem.CommunicationServices.Infrastructures.Administration;

/// <summary>Tenant-scoped operations use a transaction-local context, never a pooled session setting.</summary>
public sealed class TenantDatabase : IAsyncDisposable
{
    private readonly NpgsqlDataSource source;
    private readonly bool ownsSource;

    public TenantDatabase(NpgsqlDataSource fallback, string? scopedConnection)
    {
        ownsSource = !string.IsNullOrWhiteSpace(scopedConnection);
        source = ownsSource ? NpgsqlDataSource.Create(scopedConnection!) : fallback;
    }

    public bool IsDedicated => ownsSource;

    public async Task<(string Role, string Database, string Schema)> IdentityAsync(CancellationToken ct = default)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        return await RuntimeDatabaseGuard.IdentityAsync(connection, ct);
    }

    public async Task ValidateAsync(CancellationToken ct = default)
    {
        if (!ownsSource) return; // Transitional single-role setup, not a production security boundary.
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand("""
            SELECT NOT (r.rolsuper OR r.rolbypassrls OR r.rolcreaterole OR r.rolcreatedb)
                AND (
                    SELECT count(*) = 8 AND COALESCE(bool_and(c.relrowsecurity
                        AND NOT pg_has_role(current_user, c.relowner, 'MEMBER')), false)
                    FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname = current_schema()
                        AND c.relname IN ('tenants', 'administrators', 'admin_sessions', 'administrator_audit', 'organization_audit', 'email_domains', 'email_domain_audit', 'email_domain_query_windows')
                )
                AND NOT has_schema_privilege(current_user, current_schema(), 'CREATE')
                AND NOT EXISTS (SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                    WHERE n.nspname = current_schema() AND p.proname LIKE 'rystem_%' AND p.proname <> 'rystem_dns_reserve_manual'
                        AND has_function_privilege(current_user, p.oid, 'EXECUTE'))
                AND (SELECT count(*) = 1 AND COALESCE(bool_and(p.prosecdef AND p.pronargs = 0
                    AND NOT pg_has_role(current_user, p.proowner, 'MEMBER')
                    AND has_function_privilege(current_user, p.oid, 'EXECUTE')), false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                    WHERE n.nspname = current_schema() AND p.proname = 'rystem_dns_reserve_manual')
                AND (SELECT count(*) = 1 AND COALESCE(bool_and(
                    NOT pg_has_role(current_user, c.relowner, 'MEMBER')
                    AND NOT has_table_privilege(current_user, c.oid, 'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
                    AND NOT has_any_column_privilege(current_user, c.oid, 'SELECT,INSERT,UPDATE,REFERENCES')), false)
                    FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname = current_schema() AND c.relname = 'email_dns_global_budget')
            FROM pg_roles r WHERE r.rolname = current_user
            """, connection);
        if (await command.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("PostgresTenant must use a non-owner, non-privileged role and the migrated RLS schema.");
    }

    public async Task<TenantTransaction> OpenAsync(Guid tenantId, CancellationToken ct)
    {
        if (tenantId == Guid.Empty) throw new ArgumentException("Tenant scope is required.", nameof(tenantId));
        var connection = await source.OpenConnectionAsync(ct);
        try
        {
            var transaction = await connection.BeginTransactionAsync(ct);
            try
            {
                await using var command = new NpgsqlCommand("SELECT set_config('rystem.tenant_id', @tenant, true)", connection, transaction);
                command.Parameters.AddWithValue("tenant", tenantId.ToString("D"));
                await command.ExecuteNonQueryAsync(ct);
                return new TenantTransaction(connection, transaction);
            }
            catch
            {
                await transaction.DisposeAsync();
                throw;
            }
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public ValueTask DisposeAsync() => ownsSource ? source.DisposeAsync() : ValueTask.CompletedTask;
}

public sealed class TenantTransaction(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
{
    public NpgsqlConnection Connection { get; } = connection;
    public NpgsqlTransaction Transaction { get; } = transaction;

    public async ValueTask DisposeAsync()
    {
        try { await Transaction.DisposeAsync(); }
        finally { await Connection.DisposeAsync(); }
    }
}
