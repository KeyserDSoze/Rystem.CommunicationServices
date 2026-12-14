using Npgsql;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class PostgresApiKeyAuthenticationStore(NpgsqlDataSource dataSource) : IApiKeyAuthenticationStore, IAsyncDisposable
{
    // Ownership transfers to the store; callers must not share this pool.
    private readonly NpgsqlDataSource source = dataSource ?? throw new ArgumentNullException(nameof(dataSource));

    public PostgresApiKeyAuthenticationStore(string connectionString) : this(NpgsqlDataSource.Create(connectionString)) { }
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
            throw new InvalidOperationException("API key authentication requires a distinct role in the same database/schema.");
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
                    AND ((p.proname='rystem_api_key_auth_lookup' AND p.pronargs=1)
                        OR (p.proname='rystem_api_key_auth_current' AND p.pronargs=2))),false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname=current_schema() AND p.proname IN ('rystem_api_key_auth_lookup','rystem_api_key_auth_current'))
                AND NOT EXISTS (SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname=current_schema() AND p.proname NOT IN ('rystem_api_key_auth_lookup','rystem_api_key_auth_current')
                    AND has_function_privilege(current_user,p.oid,'EXECUTE'))
            FROM pg_roles r WHERE r.rolname=current_user
            """,connection);
        if (await command.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("API key authentication role requires only the restricted authentication functions and no table privileges.");
        validated = true;
    }

    public async Task<ApiKeyAuthenticationLookup> LookupAsync(Guid publicId, CancellationToken ct)
    {
        EnsureValidated();
        await using var command = source.CreateCommand("SELECT * FROM rystem_api_key_auth_lookup(@id)");
        command.Parameters.AddWithValue("id",publicId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return new(ApiKeyAuthenticationStatus.Invalid);
        return reader.GetInt32(0) switch
        {
            2 => new(ApiKeyAuthenticationStatus.Throttled),
            1 => new(ApiKeyAuthenticationStatus.Success,
                new(reader.GetGuid(1),publicId,reader.GetFieldValue<DateTimeOffset>(3)),reader.GetFieldValue<byte[]>(2)),
            _ => new(ApiKeyAuthenticationStatus.Invalid)
        };
    }

    public async Task<bool> IsCurrentAsync(AuthenticatedApiKey identity, CancellationToken ct)
    {
        EnsureValidated();
        if (identity.TenantId == Guid.Empty || identity.KeyId == Guid.Empty) return false;
        await using var command = source.CreateCommand("SELECT rystem_api_key_auth_current(@tenant,@id)");
        command.Parameters.AddWithValue("tenant",identity.TenantId);
        command.Parameters.AddWithValue("id",identity.KeyId);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    private void EnsureValidated()
    {
        if (!validated) throw new InvalidOperationException("API key authentication database role has not been validated.");
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();
}
