namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration043
{
    internal const string Sql = """
        -- Known browsers. Only token digests are stored, and only these functions read them.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.admin_devices (
            token_digest bytea PRIMARY KEY CHECK (octet_length(token_digest) = 32),
            tenant_id uuid NOT NULL,
            administrator_id uuid NOT NULL,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            expires_at timestamptz NOT NULL,
            FOREIGN KEY (tenant_id, administrator_id) REFERENCES __SCHEMA__.administrators(tenant_id, id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS admin_devices_administrator ON __SCHEMA__.admin_devices(tenant_id, administrator_id, created_at);

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_find_device(uuid, uuid, bytea[]) RETURNS bytea
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT d.token_digest FROM __SCHEMA__.admin_devices d
            WHERE d.tenant_id = $1 AND d.administrator_id = $2 AND d.token_digest = ANY($3) AND d.expires_at > now()
            LIMIT 1
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_find_device(uuid, uuid, bytea[]) FROM PUBLIC;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_remember_device(bytea, uuid, uuid, bigint, bytea) RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                -- The lock orders this with a concurrent reset or disable, and keeps the per-account maximum.
                PERFORM a.id FROM __SCHEMA__.administrators a
                WHERE a.tenant_id = $2 AND a.id = $3 AND a.version = $4 AND a.enabled FOR NO KEY UPDATE;
                IF NOT FOUND THEN RETURN false; END IF;
                DELETE FROM __SCHEMA__.admin_devices d WHERE d.tenant_id = $2 AND d.administrator_id = $3
                    AND (d.token_digest = $5 OR d.expires_at <= now());
                INSERT INTO __SCHEMA__.admin_devices(token_digest, tenant_id, administrator_id, expires_at)
                VALUES ($1, $2, $3, now() + interval '90 days');
                DELETE FROM __SCHEMA__.admin_devices d WHERE d.tenant_id = $2 AND d.administrator_id = $3
                    AND d.token_digest NOT IN (SELECT k.token_digest FROM __SCHEMA__.admin_devices k
                        WHERE k.tenant_id = $2 AND k.administrator_id = $3
                        ORDER BY k.created_at DESC, k.token_digest LIMIT 10);
                RETURN true;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_remember_device(bytea, uuid, uuid, bigint, bytea) FROM PUBLIC;

        -- A new password or a disabled account forgets every browser, whichever path made the change.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_forget_devices() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                DELETE FROM __SCHEMA__.admin_devices WHERE tenant_id = NEW.tenant_id AND administrator_id = NEW.id;
                RETURN NULL;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_forget_devices() FROM PUBLIC;
        DROP TRIGGER IF EXISTS administrators_forget_devices ON __SCHEMA__.administrators;
        CREATE TRIGGER administrators_forget_devices AFTER UPDATE ON __SCHEMA__.administrators
            FOR EACH ROW WHEN (OLD.password_hash <> NEW.password_hash OR (OLD.enabled AND NOT NEW.enabled))
            EXECUTE FUNCTION __SCHEMA__.rystem_forget_devices();

        -- Limits per bucket prefix: 20 per client and per account, 5 for everything else.
        ALTER TABLE __SCHEMA__.admin_attempt_windows DROP CONSTRAINT IF EXISTS admin_attempt_windows_attempts_check;
        ALTER TABLE __SCHEMA__.admin_attempt_windows ADD CONSTRAINT admin_attempt_windows_attempts_check
            CHECK (attempts BETWEEN 1 AND CASE WHEN bucket LIKE 'source-login:%' OR bucket LIKE 'login-account:%'
                OR bucket LIKE 'unknown-account:%' THEN 20 ELSE 5 END);

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_reserve_attempt(text) RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE allowed integer := CASE WHEN $1 LIKE 'source-login:%' OR $1 LIKE 'login-account:%'
                OR $1 LIKE 'unknown-account:%' THEN 20 ELSE 5 END;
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
        """;
}
