using Npgsql;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>The listener faces the Internet. Its role (PostgresMx) must be able to run exactly these functions and to
/// read no table (004-FR-033); a role that can do more stops the process.</summary>
public static class PostgresMxRoleGuard
{
    private static readonly (string Name, int Arguments)[] FeedbackOnly =
        [("rystem_feedback_accepts", 1), ("rystem_feedback_record", 5)];

    public static async Task ValidateAsync(NpgsqlDataSource source, CancellationToken ct)
    {
        await using var command = source.CreateCommand("""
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
                    AND p.pronargs=(@arguments)[array_position(@names,p.proname::text)]),false)
                    FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname=current_schema() AND p.proname::text=ANY(@names))
                AND NOT EXISTS (SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname=current_schema() AND NOT p.proname::text=ANY(@names)
                    AND has_function_privilege(current_user,p.oid,'EXECUTE'))
            FROM pg_roles r WHERE r.rolname=current_user
            """);
        command.Parameters.AddWithValue("names", FeedbackOnly.Select(x => x.Name).ToArray());
        command.Parameters.AddWithValue("arguments", FeedbackOnly.Select(x => x.Arguments).ToArray());
        if (await command.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("The MX role requires only the two feedback functions and no table privileges.");
    }
}
