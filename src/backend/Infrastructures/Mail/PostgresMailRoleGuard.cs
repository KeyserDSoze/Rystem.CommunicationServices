using Npgsql;

namespace Rystem.CommunicationServices.Infrastructures.Mail;

/// <summary>The mail capabilities can do exactly what deploy/database grants them; a role that can do more, or less,
/// stops the process.</summary>
public static class PostgresMailRoleGuard
{
    private static readonly string[] Access =
    [
        "mail_addresses:SELECT(address)", "mail_addresses:SELECT(mailbox_id)", "mail_addresses:SELECT(tenant_id)",
        "mail_principals:SELECT", "mail_grants:SELECT", "mail_mailboxes:SELECT", "mail_mailboxes:UPDATE(modseq)", "mail_settings:SELECT",
        "mail_folders:SELECT", "mail_folders:DELETE",
        "mail_folders:INSERT(tenant_id)", "mail_folders:INSERT(mailbox_id)", "mail_folders:INSERT(name)",
        "mail_folders:INSERT(uid_validity)", "mail_folders:INSERT(subscribed)",
        "mail_folders:UPDATE(name)", "mail_folders:UPDATE(uid_next)", "mail_folders:UPDATE(subscribed)",
        "mail_entries:SELECT", "mail_entries:INSERT", "mail_entries:DELETE",
        "mail_entries:UPDATE(flags)", "mail_entries:UPDATE(keywords)", "mail_entries:UPDATE(modseq)", "mail_entries:UPDATE(recent)",
        "mail_search_text:SELECT", "mail_search_text:INSERT", "mail_search_text:DELETE",
        "mail_tombstones:SELECT", "mail_tombstones:INSERT",
        "mail_content:SELECT", "mail_content:INSERT(tenant_id)", "mail_content:INSERT(id)",
        "mail_content:UPDATE(length)", "mail_content:UPDATE(sha256)", "mail_content:UPDATE(envelope)", "mail_content:UPDATE(stored)",
        "mail_uid_validity:USAGE",
        "rystem_mail_add()/9", "rystem_mail_expunge()/4", "rystem_mail_lock()/2"
    ];

    private static readonly string[] Maintenance =
        ["rystem_mail_maintain()/1", "rystem_mail_content_claim()/1", "rystem_mail_content_purged()/3"];

    private static readonly string[] Auth =
        ["rystem_mail_auth_reserve()/3", "rystem_mail_auth_lookup()/2", "rystem_mail_auth_succeeded()/6", "rystem_mail_auth_check()/4",
            "rystem_mail_auth_refund()/3", "rystem_mail_identity_providers()/1", "rystem_mail_token_link()/3",
            "rystem_mail_token_check()/4"];

    private static readonly string[] User =
    [
        "rystem_mail_auth_reserve()/3", "rystem_mail_auth_refund()/3", "rystem_mail_auth_succeeded()/6",
        "rystem_mail_identity_providers()/1", "rystem_mail_token_link()/3", "rystem_mail_user_discovery()/1",
        "rystem_mail_user_attempt()/6", "rystem_mail_user_attempt_take()/1", "rystem_mail_user_session_open()/4",
        "rystem_mail_user_invited()/3", "rystem_mail_user_session()/1", "rystem_mail_user_end()/1",
        "rystem_mail_user_passwords()/1", "rystem_mail_user_notice_prepare()/2", "rystem_mail_user_password_add()/14",
        "rystem_mail_user_password_revoke()/2", "rystem_mail_user_link_prepare()/4", "rystem_mail_user_link_by_email()/10"
    ];

    private static readonly string[] Submit =
        ["rystem_submit_check()/4", "rystem_submit_fits()/2", "rystem_submit_reserve()/1", "rystem_submit_enqueue()/10",
            "rystem_submit_content_refused()/2"];

    public static Task ValidateSubmitAsync(NpgsqlDataSource source, CancellationToken ct) =>
        ValidateAsync(source, Submit, "The mail submission role (PostgresMailSubmit) does not have exactly its grants.", ct);

    public static Task ValidateAuthAsync(NpgsqlDataSource source, CancellationToken ct) =>
        ValidateAsync(source, Auth, "The mail authentication role (PostgresMailAuth) does not have exactly its grants.", ct);

    public static Task ValidateUserAsync(NpgsqlDataSource source, CancellationToken ct) =>
        ValidateAsync(source, User, "The mail user role (PostgresMailUser) does not have exactly its grants.", ct);

    public static Task ValidateAccessAsync(NpgsqlDataSource source, CancellationToken ct) =>
        ValidateAsync(source, Access, "The mail access role (PostgresMailAccess) does not have exactly its grants.", ct);

    public static Task ValidateMaintenanceAsync(NpgsqlDataSource source, CancellationToken ct) =>
        ValidateAsync(source, Maintenance, "The mail maintenance role (PostgresMailMaintenance) does not have exactly its grants.", ct);

    /// <summary>Everything the current role may do in the application schema must be the expected list, and it may
    /// own nothing, create nothing and belong to no other role.</summary>
    internal static async Task ValidateAsync(NpgsqlDataSource source, string[] expected, string message, CancellationToken ct)
    {
        await using var command = source.CreateCommand("""
            WITH relation AS (
                SELECT c.oid, c.relname::text AS name, c.relkind, c.relowner FROM pg_class c
                JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = current_schema() AND c.relkind IN ('r','p','v','m','f','S')),
            routine AS (
                SELECT p.oid, p.proname::text AS name, p.pronargs, p.proowner, p.prosecdef FROM pg_proc p
                JOIN pg_namespace n ON n.oid = p.pronamespace
                WHERE n.nspname = current_schema()
                    AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_proc'::regclass AND d.objid = p.oid AND d.deptype = 'e')),
            held AS (
                SELECT r.name || ':' || p.privilege AS grant FROM relation r
                CROSS JOIN (VALUES ('SELECT'),('INSERT'),('UPDATE'),('DELETE'),('TRUNCATE'),('REFERENCES'),('TRIGGER')) p(privilege)
                WHERE r.relkind <> 'S' AND has_table_privilege(r.oid, p.privilege)
                UNION ALL
                SELECT r.name || ':' || p.privilege || '(' || a.attname || ')' FROM relation r
                JOIN pg_attribute a ON a.attrelid = r.oid AND a.attnum > 0 AND NOT a.attisdropped
                CROSS JOIN (VALUES ('SELECT'),('INSERT'),('UPDATE'),('REFERENCES')) p(privilege)
                WHERE r.relkind <> 'S' AND NOT has_table_privilege(r.oid, p.privilege)
                    AND has_column_privilege(r.oid, a.attnum, p.privilege)
                UNION ALL
                SELECT r.name || ':' || p.privilege FROM relation r
                CROSS JOIN (VALUES ('USAGE'),('SELECT'),('UPDATE')) p(privilege)
                WHERE r.relkind = 'S' AND has_sequence_privilege(r.oid, p.privilege)
                UNION ALL
                SELECT name || '()/' || pronargs FROM routine WHERE has_function_privilege(oid, 'EXECUTE'))
            SELECT NOT (r.rolsuper OR r.rolbypassrls OR r.rolcreaterole OR r.rolcreatedb OR r.rolreplication)
                AND NOT has_schema_privilege(current_user, current_schema(), 'CREATE')
                AND NOT EXISTS (SELECT 1 FROM pg_auth_members m WHERE m.member = r.oid)
                AND NOT EXISTS (SELECT 1 FROM relation x WHERE pg_has_role(current_user, x.relowner, 'MEMBER'))
                AND NOT EXISTS (SELECT 1 FROM routine x WHERE has_function_privilege(x.oid, 'EXECUTE')
                    AND (pg_has_role(current_user, x.proowner, 'MEMBER')
                        OR NOT x.prosecdef AND x.name NOT IN ('rystem_mail_add', 'rystem_mail_expunge')))
                AND ARRAY(SELECT h.grant FROM held h ORDER BY h.grant COLLATE "C")
                    = ARRAY(SELECT e FROM unnest(@expected) e ORDER BY e COLLATE "C")
            FROM pg_roles r WHERE r.rolname = current_user
            """);
        command.Parameters.AddWithValue("expected", expected);
        if (await command.ExecuteScalarAsync(ct) is not true) throw new InvalidOperationException(message);
    }
}
