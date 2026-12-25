namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration064
{
    internal const string Sql = """
        -- Mail client authentication (009): app passwords and failure throttling. PostgresTenant issues and revokes;
        -- PostgresMailAuth runs four functions and reads no table.

        -- A screen shows a state beside the results it comes from, so the helpers those reads call must use the
        -- caller's snapshot (STABLE), never a newer one. Writers call them in a new statement after their locks, which
        -- still sees everything committed before it.
        ALTER FUNCTION __SCHEMA__.rystem_direct_address_usable(uuid, text) STABLE;
        ALTER FUNCTION __SCHEMA__.rystem_direct_domain_ready(uuid, uuid) STABLE;
        ALTER FUNCTION __SCHEMA__.rystem_direct_dkim_current(uuid, uuid) STABLE;
        ALTER FUNCTION __SCHEMA__.rystem_direct_allowed(uuid) STABLE;

        CREATE TABLE IF NOT EXISTS __SCHEMA__.mail_app_passwords (
            tenant_id uuid NOT NULL,
            id uuid NOT NULL,
            principal_id uuid NOT NULL,
            name text NOT NULL CHECK (char_length(name) BETWEEN 1 AND 100),
            -- Public part of the password, which finds its row.
            selector text NOT NULL UNIQUE CHECK (selector ~ '^[a-z2-7]{8}$'),
            salt bytea NOT NULL CHECK (octet_length(salt) = 16),
            iterations integer NOT NULL CHECK (iterations BETWEEN 100000 AND 10000000),
            digest bytea NOT NULL CHECK (octet_length(digest) = 32),
            -- 1 imap, 2 smtp, 4 rest.
            scopes smallint NOT NULL CHECK (scopes BETWEEN 1 AND 7),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            expires_at timestamptz,
            revoked_at timestamptz,
            last_used_at timestamptz,
            last_used_protocol text CHECK (length(last_used_protocol) <= 8),
            PRIMARY KEY (tenant_id, id),
            FOREIGN KEY (tenant_id, principal_id) REFERENCES __SCHEMA__.mail_principals(tenant_id, id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS mail_app_passwords_principal ON __SCHEMA__.mail_app_passwords(tenant_id, principal_id);

        -- Keys are SHA-256 of an account, a source or both: nothing here names either.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.mail_auth_failures (
            key bytea PRIMARY KEY CHECK (octet_length(key) = 32),
            window_start timestamptz NOT NULL,
            failures integer NOT NULL
        );
        CREATE INDEX IF NOT EXISTS mail_auth_failures_window ON __SCHEMA__.mail_auth_failures(window_start);
        -- Sources that signed in to an account: a distributed attack on it does not lock them out.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.mail_auth_sources (
            account bytea NOT NULL CHECK (octet_length(account) = 32),
            source bytea NOT NULL CHECK (octet_length(source) = 32),
            succeeded_at timestamptz NOT NULL,
            PRIMARY KEY (account, source)
        );
        CREATE INDEX IF NOT EXISTS mail_auth_sources_age ON __SCHEMA__.mail_auth_sources(succeeded_at);

        ALTER TABLE __SCHEMA__.mail_app_passwords ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.mail_app_passwords;
        CREATE POLICY tenant_scope ON __SCHEMA__.mail_app_passwords
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        -- No policy: only the functions below touch these.
        ALTER TABLE __SCHEMA__.mail_auth_failures ENABLE ROW LEVEL SECURITY;
        ALTER TABLE __SCHEMA__.mail_auth_sources ENABLE ROW LEVEL SECURITY;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_auth_count(bytea) RETURNS integer
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            INSERT INTO __SCHEMA__.mail_auth_failures AS f (key, window_start, failures) VALUES ($1, clock_timestamp(), 1)
            ON CONFLICT (key) DO UPDATE SET
                window_start = CASE WHEN f.window_start <= clock_timestamp() - interval '15 minutes' THEN clock_timestamp() ELSE f.window_start END,
                failures = CASE WHEN f.window_start <= clock_timestamp() - interval '15 minutes' THEN 1 ELSE LEAST(f.failures + 1, 1000000) END
            RETURNING failures
            $function$;

        -- Counts one attempt before the password is checked, so that parallel guesses are bounded too (009-FR-008):
        -- 10 for this account from this source, 100 from this source, 100 for this account, each in 15 minutes.
        -- Arguments: pair, source, account. Rows are always taken in that order. A source that is throttled already
        -- is only read, so that it cannot add a row for every account name it makes up.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_auth_reserve(bytea, bytea, bytea) RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE allowed boolean := false;
            BEGIN
                <<attempt>>
                BEGIN
                    EXIT attempt WHEN EXISTS (SELECT 1 FROM __SCHEMA__.mail_auth_failures f
                        WHERE f.key = $2 AND f.failures >= 100 AND f.window_start > clock_timestamp() - interval '15 minutes');
                    IF __SCHEMA__.rystem_mail_auth_count($1) > 10 THEN EXIT attempt; END IF;
                    IF __SCHEMA__.rystem_mail_auth_count($2) > 100 THEN EXIT attempt; END IF;
                    IF __SCHEMA__.rystem_mail_auth_count($3) > 100 AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.mail_auth_sources s
                            WHERE s.account = $3 AND s.source = $2 AND s.succeeded_at > clock_timestamp() - interval '720 hours')
                        THEN EXIT attempt; END IF;
                    allowed := true;
                END;
                DELETE FROM __SCHEMA__.mail_auth_failures WHERE key = ANY(ARRAY(SELECT f.key FROM __SCHEMA__.mail_auth_failures f
                    WHERE f.window_start < clock_timestamp() - interval '1 hour' LIMIT 10 FOR UPDATE SKIP LOCKED));
                DELETE FROM __SCHEMA__.mail_auth_sources WHERE ctid = ANY(ARRAY(SELECT s.ctid FROM __SCHEMA__.mail_auth_sources s
                    WHERE s.succeeded_at < clock_timestamp() - interval '720 hours' LIMIT 10 FOR UPDATE SKIP LOCKED));
                RETURN allowed;
            END
            $function$;

        -- The credential a login address and selector name, while everything behind it is usable.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_auth_lookup(text, text)
            RETURNS TABLE (tenant uuid, principal uuid, credential uuid, salt bytea, iterations integer, digest bytea, scopes smallint)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT c.tenant_id, c.principal_id, c.id, c.salt, c.iterations, c.digest, c.scopes
            FROM __SCHEMA__.mail_addresses a
            JOIN __SCHEMA__.mail_mailboxes m ON m.tenant_id = a.tenant_id AND m.id = a.mailbox_id AND m.kind = 1
                AND m.enabled AND m.deleted_at IS NULL
            JOIN __SCHEMA__.mail_principals p ON p.tenant_id = m.tenant_id AND p.id = m.owner_principal_id AND p.enabled
            JOIN __SCHEMA__.email_domains d ON d.tenant_id = a.tenant_id AND d.id = a.domain_id AND d.enabled AND d.claimed AND NOT d.retired
            JOIN __SCHEMA__.tenants t ON t.id = a.tenant_id AND t.active
            JOIN __SCHEMA__.mail_app_passwords c ON c.tenant_id = p.tenant_id AND c.principal_id = p.id
            WHERE a.address = $1 AND a.released_at IS NULL AND c.selector = $2 AND c.revoked_at IS NULL
                AND (c.expires_at IS NULL OR c.expires_at > clock_timestamp())
            $function$;

        -- Gives the counted attempt back. Arguments: pair, source, account, tenant, credential, protocol.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_auth_succeeded(bytea, bytea, bytea, uuid, uuid, text) RETURNS void
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                UPDATE __SCHEMA__.mail_auth_failures SET failures = GREATEST(failures - 1, 0) WHERE key = $1;
                UPDATE __SCHEMA__.mail_auth_failures SET failures = GREATEST(failures - 1, 0) WHERE key = $2;
                UPDATE __SCHEMA__.mail_auth_failures SET failures = GREATEST(failures - 1, 0) WHERE key = $3;
                INSERT INTO __SCHEMA__.mail_auth_sources(account, source, succeeded_at) VALUES ($3, $2, clock_timestamp())
                    ON CONFLICT (account, source) DO UPDATE SET succeeded_at = excluded.succeeded_at;
                UPDATE __SCHEMA__.mail_app_passwords SET last_used_at = clock_timestamp(), last_used_protocol = $6
                    WHERE tenant_id = $4 AND id = $5
                        AND (last_used_at IS NULL OR last_used_at < clock_timestamp() - interval '1 minute' OR last_used_protocol <> $6);
            END
            $function$;

        -- Gives back an attempt that could not be judged: overload or a fault is not a wrong password.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_auth_refund(bytea, bytea, bytea) RETURNS void
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            UPDATE __SCHEMA__.mail_auth_failures SET failures = GREATEST(failures - 1, 0) WHERE key = $1;
            UPDATE __SCHEMA__.mail_auth_failures SET failures = GREATEST(failures - 1, 0) WHERE key = $2;
            UPDATE __SCHEMA__.mail_auth_failures SET failures = GREATEST(failures - 1, 0) WHERE key = $3;
            $function$;

        -- The scopes of a signed-in session while it may go on, otherwise null (009-AC-04).
        -- Arguments: tenant, principal, credential, login address.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_auth_check(uuid, uuid, uuid, text) RETURNS smallint
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT l.scopes FROM __SCHEMA__.mail_app_passwords c
            CROSS JOIN LATERAL __SCHEMA__.rystem_mail_auth_lookup($4, c.selector) l
            WHERE c.tenant_id = $1 AND c.principal_id = $2 AND c.id = $3
                AND l.tenant = $1 AND l.principal = $2 AND l.credential = $3
            $function$;

        DO $block$
        DECLARE signature text;
        BEGIN
            FOREACH signature IN ARRAY ARRAY['rystem_mail_auth_count(bytea)', 'rystem_mail_auth_reserve(bytea,bytea,bytea)',
                    'rystem_mail_auth_lookup(text,text)', 'rystem_mail_auth_succeeded(bytea,bytea,bytea,uuid,uuid,text)',
                    'rystem_mail_auth_check(uuid,uuid,uuid,text)', 'rystem_mail_auth_refund(bytea,bytea,bytea)'] LOOP
                EXECUTE 'REVOKE ALL ON FUNCTION __SCHEMA__.' || signature || ' FROM PUBLIC';
            END LOOP;
        END
        $block$;
        """;
}
