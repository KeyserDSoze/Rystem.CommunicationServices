using Npgsql;
using Rystem.CommunicationServices.Infrastructures.Administration;

namespace Rystem.CommunicationServices.Infrastructures.Email;

/// <summary>The startup check of a capability login: its own role in the application's database and schema, no table
/// privilege and exactly the named functions.</summary>
internal static class RestrictedRole
{
    public static async Task ValidateAsync(NpgsqlDataSource source, NpgsqlDataSource authSource, TenantDatabase tenant,
        string capability, (string Name, int Arguments)[] functions, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var auth = await authSource.OpenConnectionAsync(ct);
        var identity = await RuntimeDatabaseGuard.IdentityAsync(connection, ct);
        var admin = await RuntimeDatabaseGuard.IdentityAsync(auth, ct);
        var scoped = await tenant.IdentityAsync(ct);
        if (identity.Role == admin.Role || identity.Role == scoped.Role ||
            identity.Database != admin.Database || identity.Schema != admin.Schema ||
            identity.Database != scoped.Database || identity.Schema != scoped.Schema)
            throw new InvalidOperationException($"{capability} requires a distinct role in the same database/schema.");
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
                AND (SELECT count(*)=cardinality(@names) AND COALESCE(bool_and(p.prosecdef
                    AND NOT pg_has_role(current_user,p.proowner,'MEMBER')
                    AND has_function_privilege(current_user,p.oid,'EXECUTE')
                    AND p.pronargs=(@arguments::int[])[array_position(@names::text[],p.proname::text)]),false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname=current_schema() AND p.proname=ANY(@names))
                AND NOT EXISTS (SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname=current_schema() AND p.proname<>ALL(@names)
                    AND has_function_privilege(current_user,p.oid,'EXECUTE'))
            FROM pg_roles r WHERE r.rolname=current_user
            """, connection);
        command.Parameters.AddWithValue("names", functions.Select(x => x.Name).ToArray());
        command.Parameters.AddWithValue("arguments", functions.Select(x => x.Arguments).ToArray());
        if (await command.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException($"{capability} role requires only its restricted functions and no table privileges.");
    }
}
