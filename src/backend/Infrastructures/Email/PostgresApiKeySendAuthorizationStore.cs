using Npgsql;
using NpgsqlTypes;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class PostgresApiKeySendAuthorizationStore(NpgsqlDataSource dataSource) : IApiKeySendAuthorizationStore, IAsyncDisposable
{
    // Ownership transfers to the store; callers must not share this pool.
    private readonly NpgsqlDataSource source = dataSource ?? throw new ArgumentNullException(nameof(dataSource));

    public PostgresApiKeySendAuthorizationStore(string connectionString) : this(NpgsqlDataSource.Create(connectionString)) { }
    private volatile bool validated;

    public async Task ValidateAsync(NpgsqlDataSource authSource, TenantDatabase tenant, CancellationToken ct = default)
    {
        validated = false;
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var auth = await authSource.OpenConnectionAsync(ct);
        var identity = await RuntimeDatabaseGuard.IdentityAsync(connection,ct);
        var admin = await RuntimeDatabaseGuard.IdentityAsync(auth,ct);
        var scoped = await tenant.IdentityAsync(ct);
        if (identity.Role == admin.Role || identity.Role == scoped.Role ||
            identity.Database != admin.Database || identity.Schema != admin.Schema ||
            identity.Database != scoped.Database || identity.Schema != scoped.Schema)
            throw new InvalidOperationException("API key send authorization requires a distinct role in the same database/schema.");
        await using var command = new NpgsqlCommand("""
            SELECT NOT (r.rolsuper OR r.rolbypassrls OR r.rolcreaterole OR r.rolcreatedb OR r.rolreplication)
                AND NOT has_schema_privilege(current_user,current_schema(),'CREATE')
                AND NOT EXISTS (SELECT 1 FROM pg_auth_members m WHERE m.member=r.oid)
                AND NOT EXISTS (
                    SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                    WHERE n.nspname=current_schema() AND c.relkind IN ('r','p','v','m','f','S')
                    AND (pg_has_role(current_user,c.relowner,'MEMBER')
                        OR CASE WHEN c.relkind='S' THEN has_sequence_privilege(current_user,c.oid,'USAGE,SELECT,UPDATE')
                            ELSE has_table_privilege(current_user,c.oid,'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
                                OR has_any_column_privilege(current_user,c.oid,'SELECT,INSERT,UPDATE,REFERENCES') END))
                AND (SELECT count(*)=2 AND COALESCE(bool_and(p.prosecdef
                    AND NOT pg_has_role(current_user,p.proowner,'MEMBER')
                    AND has_function_privilege(current_user,p.oid,'EXECUTE')
                    AND ((p.proname='rystem_api_key_send_snapshot' AND p.pronargs=3)
                        OR (p.proname='rystem_api_key_send_current' AND p.pronargs=11))),false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname=current_schema() AND p.proname IN ('rystem_api_key_send_snapshot','rystem_api_key_send_current'))
                AND NOT EXISTS (SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname=current_schema() AND p.proname NOT IN ('rystem_api_key_send_snapshot','rystem_api_key_send_current')
                    AND has_function_privilege(current_user,p.oid,'EXECUTE'))
            FROM pg_roles r WHERE r.rolname=current_user
            """,connection);
        if (await command.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("API key send authorization role requires only the restricted send authorization functions and no table privileges.");
        validated = true;
    }

    public async Task<ApiKeySendFence?> ReadAsync(Guid tenantId, Guid keyId, Guid senderId, CancellationToken ct)
    {
        EnsureValidated();
        if (tenantId==Guid.Empty || keyId==Guid.Empty || senderId==Guid.Empty) return null;
        await using var command = source.CreateCommand("SELECT * FROM rystem_api_key_send_snapshot(@tenant,@key,@sender)");
        command.Parameters.AddWithValue("tenant",tenantId);
        command.Parameters.AddWithValue("key",keyId);
        command.Parameters.AddWithValue("sender",senderId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new(tenantId,keyId,senderId,reader.GetGuid(0),reader.GetString(1),reader.GetString(2),
            reader.GetInt64(3),reader.GetInt64(4),reader.GetInt64(5),
            reader.IsDBNull(6) ? null : reader.GetGuid(6),reader.IsDBNull(7) ? null : reader.GetInt64(7));
    }

    public async Task<bool> IsCurrentAsync(ApiKeySendFence fence, CancellationToken ct)
    {
        EnsureValidated();
        await using var command = source.CreateCommand("""
            SELECT rystem_api_key_send_current(@tenant,@key,@sender,@domain,@address,@name,@tv,@sv,@dv,@group,@gv)
            """);
        command.Parameters.AddWithValue("tenant",fence.TenantId);
        command.Parameters.AddWithValue("key",fence.KeyId);
        command.Parameters.AddWithValue("sender",fence.SenderId);
        command.Parameters.AddWithValue("domain",fence.DomainId);
        command.Parameters.AddWithValue("address",fence.Address);
        command.Parameters.AddWithValue("name",fence.DomainName);
        command.Parameters.AddWithValue("tv",fence.TenantVersion);
        command.Parameters.AddWithValue("sv",fence.SenderVersion);
        command.Parameters.AddWithValue("dv",fence.DomainVersion);
        command.Parameters.AddWithValue("group",NpgsqlDbType.Uuid,(object?)fence.GroupId ?? DBNull.Value);
        command.Parameters.AddWithValue("gv",NpgsqlDbType.Bigint,(object?)fence.GroupVersion ?? DBNull.Value);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    private void EnsureValidated()
    {
        if (!validated) throw new InvalidOperationException("API key send authorization database role has not been validated.");
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();
}
