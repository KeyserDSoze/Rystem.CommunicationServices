using System.Text.Json.Serialization;
using Npgsql;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>Trusted signing material only; never a public contract.</summary>
public sealed record DkimSigningSnapshot([property: JsonIgnore] DkimProtectedKey Key, long DomainVersion, long PublicationVersion);

public interface IDkimSigningSnapshotStore
{
    Task<DkimSigningSnapshot?> ReadAsync(Guid tenantId, Guid domainId, CancellationToken ct);
    Task<bool> IsCurrentAsync(DkimSigningSnapshot snapshot, CancellationToken ct);
}

public sealed class PostgresDkimSigningStore(NpgsqlDataSource dataSource) : IDkimSigningSnapshotStore, IAsyncDisposable
{
    // Ownership transfers to the store; callers must not share this pool.
    private readonly NpgsqlDataSource source = dataSource ?? throw new ArgumentNullException(nameof(dataSource));

    public PostgresDkimSigningStore(string connectionString) : this(NpgsqlDataSource.Create(connectionString)) { }
    private volatile bool validated;

    public async Task ValidateAsync(NpgsqlDataSource authSource, TenantDatabase tenant, CancellationToken ct)
    {
        validated = false;
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var auth = await authSource.OpenConnectionAsync(ct);
        var identity = await RuntimeDatabaseGuard.IdentityAsync(connection, ct);
        var authIdentity = await RuntimeDatabaseGuard.IdentityAsync(auth, ct);
        var scoped = await tenant.IdentityAsync(ct);
        if (identity.Role == authIdentity.Role || identity.Role == scoped.Role ||
            identity.Database != authIdentity.Database || identity.Schema != authIdentity.Schema ||
            identity.Database != scoped.Database || identity.Schema != scoped.Schema)
            throw new InvalidOperationException("DKIM signing role must use a distinct role in the same database/schema.");
        await RequireOnlySigningAsync(connection, ct);
        validated = true;
    }

    /// <summary>A delivery host has no administration roles: signing only has to differ from the delivery one.</summary>
    public async Task ValidateHostAsync(NpgsqlDataSource delivery, CancellationToken ct)
    {
        validated = false;
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var other = await delivery.OpenConnectionAsync(ct);
        var identity = await RuntimeDatabaseGuard.IdentityAsync(connection, ct);
        var host = await RuntimeDatabaseGuard.IdentityAsync(other, ct);
        if (identity.Role == host.Role || identity.Database != host.Database || identity.Schema != host.Schema)
            throw new InvalidOperationException("DKIM signing role must use a distinct role in the same database/schema.");
        await RequireOnlySigningAsync(connection, ct);
        validated = true;
    }

    private static async Task RequireOnlySigningAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT NOT (r.rolsuper OR r.rolbypassrls OR r.rolcreaterole OR r.rolcreatedb OR r.rolreplication)
                AND NOT has_schema_privilege(current_user, current_schema(), 'CREATE')
                AND NOT EXISTS (SELECT 1 FROM pg_auth_members m WHERE m.member = r.oid)
                AND NOT EXISTS (
                    SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname = current_schema() AND c.relkind IN ('r','p','v','m','f','S')
                    AND (pg_has_role(current_user, c.relowner, 'MEMBER')
                        OR CASE WHEN c.relkind='S' THEN has_sequence_privilege(current_user,c.oid,'USAGE,SELECT,UPDATE')
                            ELSE has_table_privilege(current_user, c.oid, 'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
                                OR has_any_column_privilege(current_user, c.oid, 'SELECT,INSERT,UPDATE,REFERENCES') END))
                AND (SELECT count(*) = 2 AND COALESCE(bool_and(p.prosecdef
                    AND NOT pg_has_role(current_user, p.proowner, 'MEMBER')
                    AND has_function_privilege(current_user, p.oid, 'EXECUTE')
                    AND ((p.proname='rystem_dkim_signing_snapshot' AND p.pronargs=2)
                        OR (p.proname='rystem_dkim_signing_current' AND p.pronargs=5))), false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                    WHERE n.nspname = current_schema() AND p.proname IN ('rystem_dkim_signing_snapshot','rystem_dkim_signing_current'))
                AND NOT EXISTS (
                    SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                    WHERE n.nspname = current_schema() AND p.proname NOT IN ('rystem_dkim_signing_snapshot','rystem_dkim_signing_current')
                        AND has_function_privilege(current_user, p.oid, 'EXECUTE'))
            FROM pg_roles r WHERE r.rolname = current_user
            """, connection);
        if (await command.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("DKIM signing role requires only the two restricted signing functions and no table privileges.");
    }


    public async Task<DkimSigningSnapshot?> ReadAsync(Guid tenantId, Guid domainId, CancellationToken ct)
    {
        EnsureValidated();
        if (tenantId == Guid.Empty || domainId == Guid.Empty) return null;
        await using var command = source.CreateCommand("SELECT * FROM rystem_dkim_signing_snapshot(@tenant,@domain)");
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("domain", domainId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var identity = new DkimKeyIdentity(tenantId, domainId, reader.GetGuid(0), reader.GetString(1));
        if (!identity.IsValid()) return null;
        var key = new DkimProtectedKey(new(identity, reader.GetString(2)), reader.GetString(3), reader.GetFieldValue<byte[]>(4));
        return new(key, reader.GetInt64(5), reader.GetInt64(6));
    }

    public async Task<bool> IsCurrentAsync(DkimSigningSnapshot snapshot, CancellationToken ct)
    {
        EnsureValidated();
        var identity = snapshot.Key.PublicKey.Identity;
        await using var command = source.CreateCommand("SELECT rystem_dkim_signing_current(@tenant,@domain,@key,@domain_version,@publication_version)");
        command.Parameters.AddWithValue("tenant", identity.TenantId);
        command.Parameters.AddWithValue("domain", identity.DomainId);
        command.Parameters.AddWithValue("key", identity.KeyId);
        command.Parameters.AddWithValue("domain_version", snapshot.DomainVersion);
        command.Parameters.AddWithValue("publication_version", snapshot.PublicationVersion);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    private void EnsureValidated()
    {
        if (!validated) throw new InvalidOperationException("Signing database role has not been validated.");
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();
}
