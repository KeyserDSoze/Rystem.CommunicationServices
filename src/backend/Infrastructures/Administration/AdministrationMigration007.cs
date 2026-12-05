namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration007
{
    internal const string Sql = """
        ALTER TABLE __SCHEMA__.administrator_audit DROP CONSTRAINT administrator_audit_action_check;
        ALTER TABLE __SCHEMA__.administrator_audit ADD CONSTRAINT administrator_audit_action_check
            CHECK (action IN ('administrator.created', 'administrator.disabled', 'administrator.enabled',
                'administrator.bootstrapped', 'administrator.password_changed'));
        ALTER TABLE __SCHEMA__.organization_audit DROP CONSTRAINT organization_audit_action_check;
        ALTER TABLE __SCHEMA__.organization_audit ADD CONSTRAINT organization_audit_action_check
            CHECK (action IN ('organization.created', 'organization.renamed'));
        ALTER TABLE __SCHEMA__.admin_attempt_windows DROP CONSTRAINT admin_attempt_windows_attempts_check;
        ALTER TABLE __SCHEMA__.admin_attempt_windows ADD CONSTRAINT admin_attempt_windows_attempts_check
            CHECK (attempts BETWEEN 1 AND CASE WHEN bucket LIKE 'source-login:%' THEN 20 ELSE 5 END);
        CREATE INDEX admin_attempt_windows_started ON __SCHEMA__.admin_attempt_windows(started_at);

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_replace_password(uuid, uuid, bigint, text) RETURNS boolean
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            WITH changed AS (
                UPDATE __SCHEMA__.administrators SET password_hash = $4, must_change_password = false, version = version + 1
                WHERE tenant_id = $1 AND id = $2 AND version = $3 AND enabled RETURNING tenant_id, id
            ), audited AS (
                INSERT INTO __SCHEMA__.administrator_audit(id, tenant_id, actor_administrator_id, target_administrator_id, action)
                SELECT gen_random_uuid(), tenant_id, id, id, 'administrator.password_changed' FROM changed RETURNING 1
            ) SELECT EXISTS (SELECT 1 FROM audited)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_replace_password(uuid, uuid, bigint, text) FROM PUBLIC;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_reserve_attempt(text) RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE allowed integer := CASE WHEN $1 LIKE 'source-login:%' THEN 20 ELSE 5 END;
            BEGIN
                -- Bounded cleanup, without waiting on active throttle buckets.
                DELETE FROM __SCHEMA__.admin_attempt_windows
                WHERE bucket IN (SELECT w.bucket FROM __SCHEMA__.admin_attempt_windows w
                    WHERE w.started_at < statement_timestamp() - interval '1 day'
                    ORDER BY w.started_at LIMIT 100 FOR UPDATE SKIP LOCKED);
                INSERT INTO __SCHEMA__.admin_attempt_windows(bucket, started_at, attempts)
                VALUES ($1, statement_timestamp(), 1)
                ON CONFLICT (bucket) DO UPDATE SET
                    started_at = CASE WHEN admin_attempt_windows.started_at <= statement_timestamp() - interval '1 minute'
                        THEN statement_timestamp() ELSE admin_attempt_windows.started_at END,
                    attempts = CASE WHEN admin_attempt_windows.started_at <= statement_timestamp() - interval '1 minute'
                        THEN 1 ELSE admin_attempt_windows.attempts + 1 END
                WHERE admin_attempt_windows.started_at <= statement_timestamp() - interval '1 minute'
                    OR admin_attempt_windows.attempts < allowed;
                RETURN FOUND;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_reserve_attempt(text) FROM PUBLIC;
        """;
}
