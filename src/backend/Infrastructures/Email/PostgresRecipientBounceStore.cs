using Npgsql;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Email;

public sealed class PostgresRecipientBounceStore(NpgsqlDataSource dataSource) : IRecipientBounceStore, IAsyncDisposable
{
    // Ownership transfers to the store; callers must not share this pool.
    private readonly NpgsqlDataSource source = dataSource ?? throw new ArgumentNullException(nameof(dataSource));

    public PostgresRecipientBounceStore(string connectionString) : this(NpgsqlDataSource.Create(connectionString)) { }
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
            throw new InvalidOperationException("Recipient bounce requires a distinct role in the same database/schema.");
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
                AND (SELECT count(*)=1 AND COALESCE(bool_and(p.prosecdef
                    AND NOT pg_has_role(current_user,p.proowner,'MEMBER')
                    AND has_function_privilege(current_user,p.oid,'EXECUTE')
                    AND p.pronargs=4),false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname=current_schema() AND p.proname='rystem_api_key_bounce_record')
                AND NOT EXISTS (SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname=current_schema() AND p.proname<>'rystem_api_key_bounce_record'
                    AND has_function_privilege(current_user,p.oid,'EXECUTE'))
            FROM pg_roles r WHERE r.rolname=current_user
            """,connection);
        if (await command.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("Recipient bounce role requires only the restricted recipient bounce function and no table privileges.");
        validated = true;
    }

    public async Task<BounceRecordStatus> RecordAsync(Guid tenantId,Guid messageId,string recipient,RecipientBounceKind kind,CancellationToken ct)
    {
        if (!validated) throw new InvalidOperationException("Recipient bounce database role has not been validated.");
        if (tenantId==Guid.Empty || messageId==Guid.Empty || !Enum.IsDefined(kind)) return BounceRecordStatus.Denied;
        await using var command=source.CreateCommand("SELECT rystem_api_key_bounce_record(@tenant,@message,@recipient,@kind)");
        command.Parameters.AddWithValue("tenant",tenantId);
        command.Parameters.AddWithValue("message",messageId);
        command.Parameters.AddWithValue("recipient",recipient);
        command.Parameters.AddWithValue("kind",(int)kind);
        return await command.ExecuteScalarAsync(ct) switch
        {
            1 => BounceRecordStatus.Recorded,
            2 => BounceRecordStatus.Unchanged,
            3 => BounceRecordStatus.RecordedWithTenantHold,
            _ => BounceRecordStatus.Denied
        };
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();
}
