namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration045
{
    internal const string Sql = """
        -- Second factor. The secret is ciphertext whose key lives outside the database; recovery codes are digests.
        -- Only the functions below read or write these tables.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.admin_mfa (
            tenant_id uuid NOT NULL,
            administrator_id uuid NOT NULL,
            secret bytea CHECK (octet_length(secret) <= 1024),
            pending_secret bytea CHECK (octet_length(pending_secret) <= 1024),
            pending_expires_at timestamptz,
            last_step bigint NOT NULL DEFAULT 0,
            failures integer NOT NULL DEFAULT 0 CHECK (failures >= 0),
            blocked_until timestamptz,
            PRIMARY KEY (tenant_id, administrator_id),
            FOREIGN KEY (tenant_id, administrator_id) REFERENCES __SCHEMA__.administrators(tenant_id, id) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS __SCHEMA__.admin_recovery_codes (
            tenant_id uuid NOT NULL,
            administrator_id uuid NOT NULL,
            digest bytea NOT NULL CHECK (octet_length(digest) = 32),
            used_at timestamptz,
            PRIMARY KEY (tenant_id, administrator_id, digest),
            FOREIGN KEY (tenant_id, administrator_id) REFERENCES __SCHEMA__.administrators(tenant_id, id) ON DELETE CASCADE
        );

        -- A session is complete only when its sign-in proved a code. Existing sessions did not.
        ALTER TABLE __SCHEMA__.admin_sessions ADD COLUMN IF NOT EXISTS mfa_verified boolean NOT NULL DEFAULT false;

        ALTER TABLE __SCHEMA__.administrator_audit DROP CONSTRAINT IF EXISTS administrator_audit_action_check;
        ALTER TABLE __SCHEMA__.administrator_audit ADD CONSTRAINT administrator_audit_action_check
            CHECK (action IN ('administrator.created', 'administrator.disabled', 'administrator.enabled',
                'administrator.bootstrapped', 'administrator.password_changed', 'administrator.password_reset',
                'administrator.recovered', 'administrator.mfa_enrolled', 'administrator.mfa_replaced',
                'administrator.recovery_code_used', 'administrator.recovery_codes_regenerated'));

        DROP FUNCTION IF EXISTS __SCHEMA__.rystem_create_session(bytea, uuid, uuid, bigint);
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_create_session(bytea, uuid, uuid, bigint, boolean) RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                PERFORM t.id FROM __SCHEMA__.tenants t WHERE t.id = $2 AND t.active FOR SHARE;
                IF NOT FOUND THEN RETURN false; END IF;
                DELETE FROM __SCHEMA__.admin_sessions WHERE expires_at <= now();
                INSERT INTO __SCHEMA__.admin_sessions(token_digest, tenant_id, administrator_id, credential_version, expires_at, mfa_verified)
                SELECT $1, a.tenant_id, a.id, a.version, now() + interval '8 hours', $5
                FROM __SCHEMA__.administrators a
                WHERE a.tenant_id = $2 AND a.id = $3 AND a.version = $4 AND a.enabled;
                RETURN FOUND;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_create_session(bytea, uuid, uuid, bigint, boolean) FROM PUBLIC;

        DROP FUNCTION IF EXISTS __SCHEMA__.rystem_find_session(bytea);
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_find_session(bytea) RETURNS TABLE (tenant_id uuid, id uuid, username text, password_hash text, must_change_password boolean, version bigint, is_bootstrap boolean, mfa_verified boolean)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT a.tenant_id, a.id, a.username, ''::text, a.must_change_password, a.version, a.is_bootstrap, s.mfa_verified
            FROM __SCHEMA__.admin_sessions s JOIN __SCHEMA__.administrators a
                ON a.tenant_id = s.tenant_id AND a.id = s.administrator_id AND a.version = s.credential_version
            JOIN __SCHEMA__.tenants t ON t.id = a.tenant_id
            WHERE s.token_digest = $1 AND s.expires_at > now() AND a.enabled AND t.active
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_find_session(bytea) FROM PUBLIC;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mfa_read(uuid, uuid)
            RETURNS TABLE (secret bytea, pending_secret bytea, recovery_remaining integer, blocked boolean)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT m.secret, CASE WHEN m.pending_expires_at > clock_timestamp() THEN m.pending_secret END,
                (SELECT count(*)::integer FROM __SCHEMA__.admin_recovery_codes c
                    WHERE c.tenant_id = m.tenant_id AND c.administrator_id = m.administrator_id AND c.used_at IS NULL),
                COALESCE(m.blocked_until > clock_timestamp(), false)
            FROM __SCHEMA__.admin_mfa m
            JOIN __SCHEMA__.administrators a ON a.tenant_id = m.tenant_id AND a.id = m.administrator_id
            JOIN __SCHEMA__.tenants t ON t.id = m.tenant_id
            WHERE m.tenant_id = $1 AND m.administrator_id = $2 AND a.enabled AND t.active
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_mfa_read(uuid, uuid) FROM PUBLIC;

        -- $3 is the credential version of the signed-in session, so a reset in between refuses the change.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mfa_start(uuid, uuid, bigint, bytea) RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                PERFORM t.id FROM __SCHEMA__.tenants t WHERE t.id = $1 AND t.active FOR SHARE;
                IF NOT FOUND THEN RETURN false; END IF;
                PERFORM a.id FROM __SCHEMA__.administrators a
                WHERE a.tenant_id = $1 AND a.id = $2 AND a.version = $3 AND a.enabled AND NOT a.must_change_password
                FOR NO KEY UPDATE;
                IF NOT FOUND THEN RETURN false; END IF;
                INSERT INTO __SCHEMA__.admin_mfa(tenant_id, administrator_id, pending_secret, pending_expires_at)
                VALUES ($1, $2, $4, clock_timestamp() + interval '10 minutes')
                ON CONFLICT (tenant_id, administrator_id) DO UPDATE
                    SET pending_secret = excluded.pending_secret, pending_expires_at = excluded.pending_expires_at;
                RETURN true;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_mfa_start(uuid, uuid, bigint, bytea) FROM PUBLIC;

        -- Moves the pending secret into use, replaces the recovery codes, ends every session and forgets every browser.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mfa_confirm(uuid, uuid, bigint, bytea, bigint, bytea[]) RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE replaced boolean;
            BEGIN
                IF cardinality($6) <> 10 THEN RETURN false; END IF;
                PERFORM t.id FROM __SCHEMA__.tenants t WHERE t.id = $1 AND t.active FOR SHARE;
                IF NOT FOUND THEN RETURN false; END IF;
                PERFORM a.id FROM __SCHEMA__.administrators a
                WHERE a.tenant_id = $1 AND a.id = $2 AND a.version = $3 AND a.enabled AND NOT a.must_change_password FOR UPDATE;
                IF NOT FOUND THEN RETURN false; END IF;
                SELECT m.secret IS NOT NULL INTO replaced FROM __SCHEMA__.admin_mfa m
                WHERE m.tenant_id = $1 AND m.administrator_id = $2 AND m.pending_secret = $4
                    AND m.pending_expires_at > clock_timestamp() FOR UPDATE;
                IF NOT FOUND THEN RETURN false; END IF;
                UPDATE __SCHEMA__.admin_mfa m SET secret = $4, pending_secret = NULL, pending_expires_at = NULL,
                    last_step = $5, failures = 0, blocked_until = NULL
                WHERE m.tenant_id = $1 AND m.administrator_id = $2;
                DELETE FROM __SCHEMA__.admin_recovery_codes c WHERE c.tenant_id = $1 AND c.administrator_id = $2;
                INSERT INTO __SCHEMA__.admin_recovery_codes(tenant_id, administrator_id, digest)
                SELECT $1, $2, d FROM unnest($6) d;
                UPDATE __SCHEMA__.administrators a SET version = a.version + 1 WHERE a.tenant_id = $1 AND a.id = $2;
                DELETE FROM __SCHEMA__.admin_sessions s WHERE s.tenant_id = $1 AND s.administrator_id = $2;
                DELETE FROM __SCHEMA__.admin_devices d WHERE d.tenant_id = $1 AND d.administrator_id = $2;
                INSERT INTO __SCHEMA__.administrator_audit(id, tenant_id, actor_administrator_id, target_administrator_id, action)
                VALUES (gen_random_uuid(), $1, $2, $2,
                    CASE WHEN replaced THEN 'administrator.mfa_replaced' ELSE 'administrator.mfa_enrolled' END);
                RETURN true;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_mfa_confirm(uuid, uuid, bigint, bytea, bigint, bytea[]) FROM PUBLIC;

        -- Accepts a time step once: concurrent and repeated submissions of a code find it taken.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mfa_use_step(uuid, uuid, bytea, bigint) RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                UPDATE __SCHEMA__.admin_mfa m SET last_step = $4, failures = 0, blocked_until = NULL
                WHERE m.tenant_id = $1 AND m.administrator_id = $2 AND m.secret = $3 AND m.last_step < $4;
                RETURN FOUND;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_mfa_use_step(uuid, uuid, bytea, bigint) FROM PUBLIC;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mfa_use_recovery(uuid, uuid, bytea) RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                UPDATE __SCHEMA__.admin_recovery_codes c SET used_at = clock_timestamp()
                WHERE c.tenant_id = $1 AND c.administrator_id = $2 AND c.digest = $3 AND c.used_at IS NULL;
                IF NOT FOUND THEN RETURN false; END IF;
                UPDATE __SCHEMA__.admin_mfa m SET failures = 0, blocked_until = NULL
                WHERE m.tenant_id = $1 AND m.administrator_id = $2;
                INSERT INTO __SCHEMA__.administrator_audit(id, tenant_id, actor_administrator_id, target_administrator_id, action)
                VALUES (gen_random_uuid(), $1, $2, $2, 'administrator.recovery_code_used');
                RETURN true;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_mfa_use_recovery(uuid, uuid, bytea) FROM PUBLIC;

        -- After ten wrong codes in a row, each further one stops unknown browsers for fifteen minutes.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mfa_failed(uuid, uuid) RETURNS void
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            UPDATE __SCHEMA__.admin_mfa m SET failures = m.failures + 1,
                blocked_until = CASE WHEN m.failures + 1 >= 10 THEN clock_timestamp() + interval '15 minutes' ELSE m.blocked_until END
            WHERE m.tenant_id = $1 AND m.administrator_id = $2
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_mfa_failed(uuid, uuid) FROM PUBLIC;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mfa_recovery_codes(uuid, uuid, bigint, bytea[]) RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF cardinality($4) <> 10 THEN RETURN false; END IF;
                PERFORM t.id FROM __SCHEMA__.tenants t WHERE t.id = $1 AND t.active FOR SHARE;
                IF NOT FOUND THEN RETURN false; END IF;
                PERFORM a.id FROM __SCHEMA__.administrators a
                WHERE a.tenant_id = $1 AND a.id = $2 AND a.version = $3 AND a.enabled AND NOT a.must_change_password FOR UPDATE;
                IF NOT FOUND THEN RETURN false; END IF;
                PERFORM m.administrator_id FROM __SCHEMA__.admin_mfa m
                WHERE m.tenant_id = $1 AND m.administrator_id = $2 AND m.secret IS NOT NULL FOR UPDATE;
                IF NOT FOUND THEN RETURN false; END IF;
                DELETE FROM __SCHEMA__.admin_recovery_codes c WHERE c.tenant_id = $1 AND c.administrator_id = $2;
                INSERT INTO __SCHEMA__.admin_recovery_codes(tenant_id, administrator_id, digest)
                SELECT $1, $2, d FROM unnest($4) d;
                INSERT INTO __SCHEMA__.administrator_audit(id, tenant_id, actor_administrator_id, target_administrator_id, action)
                VALUES (gen_random_uuid(), $1, $2, $2, 'administrator.recovery_codes_regenerated');
                RETURN true;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_mfa_recovery_codes(uuid, uuid, bigint, bytea[]) FROM PUBLIC;

        -- A colleague's reset now also removes the second factor. Same signature, so its grant is kept.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_reset_password(uuid, uuid, bigint, uuid, text) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE platform boolean;
            BEGIN
                -- Same lock order as membership changes. Sign-in takes the tenant row too.
                PERFORM t.id FROM __SCHEMA__.tenants t WHERE t.id = $1 AND t.active FOR UPDATE;
                IF NOT FOUND THEN RETURN 1; END IF;
                PERFORM a.id FROM __SCHEMA__.administrators a
                WHERE a.tenant_id = $1 AND a.id = $2 AND a.version = $3 AND a.enabled AND NOT a.must_change_password FOR UPDATE;
                IF NOT FOUND THEN RETURN 1; END IF;
                SELECT a.is_bootstrap INTO platform FROM __SCHEMA__.administrators a WHERE a.tenant_id = $1 AND a.id = $4 FOR UPDATE;
                IF NOT FOUND THEN RETURN 2; END IF;
                IF platform OR $4 = $2 THEN RETURN 1; END IF;
                UPDATE __SCHEMA__.administrators SET password_hash = $5, must_change_password = true, version = version + 1
                WHERE tenant_id = $1 AND id = $4;
                DELETE FROM __SCHEMA__.admin_sessions WHERE tenant_id = $1 AND administrator_id = $4;
                DELETE FROM __SCHEMA__.admin_recovery_codes WHERE tenant_id = $1 AND administrator_id = $4;
                DELETE FROM __SCHEMA__.admin_mfa WHERE tenant_id = $1 AND administrator_id = $4;
                INSERT INTO __SCHEMA__.administrator_audit(id, tenant_id, actor_administrator_id, target_administrator_id, action)
                VALUES (gen_random_uuid(), $1, $2, $4, 'administrator.password_reset');
                RETURN 0;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_reset_password(uuid, uuid, bigint, uuid, text) FROM PUBLIC;

        -- Offline recovery for the schema owner, now also the way back from a lost authenticator or key ring.
        -- Never grant it to a runtime role.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_recover_administrator(uuid, text, text, text)
            RETURNS TABLE (recovered_tenant uuid, recovered_administrator uuid)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE organization uuid := $1; target uuid; account text;
            BEGIN
                IF organization IS NULL THEN
                    SELECT a.tenant_id INTO organization FROM __SCHEMA__.administrators a WHERE a.is_bootstrap AND a.username = $2;
                END IF;
                PERFORM t.id FROM __SCHEMA__.tenants t WHERE t.id = organization AND t.active FOR UPDATE;
                IF NOT FOUND THEN RETURN; END IF;
                SELECT a.id INTO target FROM __SCHEMA__.administrators a
                WHERE a.tenant_id = organization AND a.username = $2 FOR UPDATE;
                IF NOT FOUND THEN RETURN; END IF;
                UPDATE __SCHEMA__.administrators a
                SET password_hash = $3, must_change_password = true, enabled = true, version = a.version + 1
                WHERE a.tenant_id = organization AND a.id = target;
                DELETE FROM __SCHEMA__.admin_sessions s WHERE s.tenant_id = organization AND s.administrator_id = target;
                DELETE FROM __SCHEMA__.admin_devices d WHERE d.tenant_id = organization AND d.administrator_id = target;
                DELETE FROM __SCHEMA__.admin_recovery_codes c WHERE c.tenant_id = organization AND c.administrator_id = target;
                DELETE FROM __SCHEMA__.admin_mfa m WHERE m.tenant_id = organization AND m.administrator_id = target;
                account := replace(target::text, '-', '');
                DELETE FROM __SCHEMA__.admin_attempt_windows w
                WHERE w.bucket IN ('password:' || account, 'code:' || account, 'login-account:' || account, 'unknown-account:' || $4)
                    OR w.bucket LIKE 'login:' || account || ':%' OR w.bucket LIKE 'unknown:%:' || $4;
                INSERT INTO __SCHEMA__.administrator_audit(id, tenant_id, actor_administrator_id, target_administrator_id, action)
                VALUES (gen_random_uuid(), organization, target, target, 'administrator.recovered');
                RETURN QUERY SELECT organization, target;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_recover_administrator(uuid, text, text, text) FROM PUBLIC;
        """;
}
