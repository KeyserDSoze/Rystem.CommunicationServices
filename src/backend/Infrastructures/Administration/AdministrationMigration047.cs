namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration047
{
    internal const string Sql = """
        -- How each organization delivers (002). No runtime role reads or writes these tables: the functions
        -- below check the tenant scope or the current platform administrator, and never return a password.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_transport_policies (
            tenant_id uuid PRIMARY KEY REFERENCES __SCHEMA__.tenants(id) ON DELETE CASCADE,
            allow_platform_relay boolean NOT NULL DEFAULT true,
            allow_tenant_relay boolean NOT NULL DEFAULT true,
            allow_direct boolean NOT NULL DEFAULT false,
            revision bigint NOT NULL CHECK (revision > 0),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );

        -- Organizations that exist at the upgrade keep sending through the platform relay. Only the run that
        -- creates the table selects it, so a replay never chooses for a newer organization.
        DO $upgrade$
        BEGIN
            IF to_regclass('__SCHEMA__.email_transport_configurations') IS NULL THEN
                CREATE TABLE __SCHEMA__.email_transport_configurations (
                    tenant_id uuid PRIMARY KEY REFERENCES __SCHEMA__.tenants(id) ON DELETE CASCADE,
                    selected_kind smallint NOT NULL CHECK (selected_kind IN (1, 2, 3)),
                    relay_host text,
                    relay_port integer CHECK (relay_port BETWEEN 1 AND 65535),
                    relay_tls smallint CHECK (relay_tls IN (1, 2)),
                    relay_username text,
                    relay_secret bytea CHECK (octet_length(relay_secret) BETWEEN 30 AND 4096),
                    relay_key_id text,
                    relay_credential_revision bigint CHECK (relay_credential_revision > 0),
                    return_path_mode smallint NOT NULL DEFAULT 1 CHECK (return_path_mode IN (1, 2)),
                    retry_window_hours integer NOT NULL DEFAULT 120 CHECK (retry_window_hours BETWEEN 1 AND 120),
                    revision bigint NOT NULL DEFAULT 1 CHECK (revision > 0),
                    updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
                    CONSTRAINT email_transport_relay CHECK (num_nulls(relay_host, relay_port, relay_tls, relay_username,
                        relay_secret, relay_key_id, relay_credential_revision) IN (0, 7)),
                    CONSTRAINT email_transport_selected_relay CHECK (selected_kind <> 2 OR relay_host IS NOT NULL)
                );
                INSERT INTO __SCHEMA__.email_transport_configurations (tenant_id, selected_kind)
                    SELECT t.id, 1 FROM __SCHEMA__.tenants t;
            END IF;
        END
        $upgrade$;

        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_platform_relay (
            singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
            relay_host text NOT NULL,
            relay_port integer NOT NULL CHECK (relay_port BETWEEN 1 AND 65535),
            relay_tls smallint NOT NULL CHECK (relay_tls IN (1, 2)),
            relay_username text NOT NULL,
            relay_secret bytea NOT NULL CHECK (octet_length(relay_secret) BETWEEN 30 AND 4096),
            relay_key_id text NOT NULL,
            relay_credential_revision bigint NOT NULL CHECK (relay_credential_revision > 0),
            return_path_mode smallint NOT NULL CHECK (return_path_mode IN (1, 2)),
            revision bigint NOT NULL CHECK (revision > 0),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );

        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_transport_audit (
            id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
            tenant_id uuid REFERENCES __SCHEMA__.tenants(id) ON DELETE CASCADE,
            actor_tenant_id uuid NOT NULL,
            actor_administrator_id uuid NOT NULL,
            action text NOT NULL CHECK (action IN ('transport.saved', 'transport.tested', 'policy.saved',
                'platform_relay.saved', 'platform_relay.tested')),
            selected_kind smallint,
            occurred_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );

        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_transport_test_windows (
            owner uuid PRIMARY KEY,
            started_at timestamptz NOT NULL,
            attempts integer NOT NULL
        );

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_transport_admin(uuid, uuid, bigint) RETURNS boolean
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT $1 IS NOT DISTINCT FROM NULLIF(current_setting('rystem.tenant_id', true), '')::uuid
                AND EXISTS (SELECT 1 FROM __SCHEMA__.tenants t JOIN __SCHEMA__.administrators a ON a.tenant_id = t.id
                    WHERE t.id = $1 AND t.active AND a.id = $2 AND a.version = $3 AND a.enabled AND NOT a.must_change_password)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_transport_admin(uuid, uuid, bigint) FROM PUBLIC;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_admin(uuid, uuid, bigint) RETURNS boolean
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT EXISTS (SELECT 1 FROM __SCHEMA__.administrators a WHERE a.tenant_id = $1 AND a.id = $2
                AND a.version = $3 AND a.is_bootstrap AND a.enabled AND NOT a.must_change_password)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_platform_admin(uuid, uuid, bigint) FROM PUBLIC;

        -- Five connection tests a minute for each organization and for the platform relay.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_transport_test_slot(uuid) RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE instant timestamptz := clock_timestamp(); used integer;
            BEGIN
                INSERT INTO __SCHEMA__.email_transport_test_windows AS w (owner, started_at, attempts) VALUES ($1, instant, 1)
                ON CONFLICT (owner) DO UPDATE SET
                    started_at = CASE WHEN w.started_at <= instant - interval '1 minute' THEN instant ELSE w.started_at END,
                    attempts = CASE WHEN w.started_at <= instant - interval '1 minute' THEN 1 ELSE LEAST(w.attempts + 1, 6) END
                RETURNING w.attempts INTO used;
                RETURN used <= 5;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_transport_test_slot(uuid) FROM PUBLIC;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_transport_read(uuid, uuid, bigint)
            RETURNS TABLE (selected_kind smallint, relay_host text, relay_port integer, relay_tls smallint,
                relay_username text, return_path_mode smallint, retry_window_hours integer, revision bigint,
                allow_platform_relay boolean, allow_tenant_relay boolean, allow_direct boolean, policy_revision bigint)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT c.selected_kind, c.relay_host, c.relay_port, c.relay_tls, c.relay_username,
                COALESCE(c.return_path_mode, 1::smallint), COALESCE(c.retry_window_hours, 120), COALESCE(c.revision, 0),
                COALESCE(p.allow_platform_relay, true), COALESCE(p.allow_tenant_relay, true), COALESCE(p.allow_direct, false),
                COALESCE(p.revision, 0)
            FROM (SELECT 1) one
            LEFT JOIN __SCHEMA__.email_transport_configurations c ON c.tenant_id = $1
            LEFT JOIN __SCHEMA__.email_transport_policies p ON p.tenant_id = $1
            WHERE __SCHEMA__.rystem_transport_admin($1, $2, $3)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_transport_read(uuid, uuid, bigint) FROM PUBLIC;

        -- What an organization has selected, for the current tenant scope only. No relay settings.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_transport_selection(uuid)
            RETURNS TABLE (selected_kind smallint, relay_configured boolean, return_path_mode smallint,
                retry_window_hours integer, revision bigint, allow_platform_relay boolean, allow_tenant_relay boolean,
                allow_direct boolean, policy_revision bigint)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT c.selected_kind, c.relay_host IS NOT NULL, COALESCE(c.return_path_mode, 1::smallint),
                COALESCE(c.retry_window_hours, 120), COALESCE(c.revision, 0), COALESCE(p.allow_platform_relay, true),
                COALESCE(p.allow_tenant_relay, true), COALESCE(p.allow_direct, false), COALESCE(p.revision, 0)
            FROM __SCHEMA__.tenants t
            LEFT JOIN __SCHEMA__.email_transport_configurations c ON c.tenant_id = t.id
            LEFT JOIN __SCHEMA__.email_transport_policies p ON p.tenant_id = t.id
            WHERE t.id = $1 AND t.active AND $1 = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_transport_selection(uuid) FROM PUBLIC;

        -- tenant, actor, version, kind, host, port, tls, username, secret, key id, return path, window, expected.
        -- 0 saved, 1 forbidden, 2 conflict, 3 not allowed, 4 relay required, 5 invalid, 6 password required.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_transport_save(uuid, uuid, bigint, smallint, text, integer,
            smallint, text, bytea, text, smallint, integer, bigint) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE saved __SCHEMA__.email_transport_configurations%ROWTYPE;
            BEGIN
                IF NOT __SCHEMA__.rystem_transport_admin($1, $2, $3) THEN RETURN 1; END IF;
                IF $4 = 3 THEN RETURN 3; END IF;
                IF $4 IS NULL OR $4 NOT IN (1, 2) OR $11 IS DISTINCT FROM 1 OR $12 IS NULL OR $12 NOT BETWEEN 1 AND 120
                    OR $13 IS NULL OR $13 < 0 THEN RETURN 5; END IF;
                PERFORM pg_advisory_xact_lock(hashtextextended('rystem.transport:' || $1::text, 0));
                SELECT c.* INTO saved FROM __SCHEMA__.email_transport_configurations c WHERE c.tenant_id = $1 FOR UPDATE;
                IF COALESCE(saved.revision, 0) <> $13 THEN RETURN 2; END IF;
                IF EXISTS (SELECT 1 FROM __SCHEMA__.email_transport_policies p WHERE p.tenant_id = $1
                        AND NOT CASE $4 WHEN 1 THEN p.allow_platform_relay ELSE p.allow_tenant_relay END) THEN RETURN 3; END IF;
                -- A saved password stays only with the destination and user it was entered for.
                IF $5 IS NOT NULL AND $9 IS NULL AND (saved.relay_secret IS NULL
                        OR (saved.relay_host, saved.relay_port, saved.relay_tls, saved.relay_username)
                            IS DISTINCT FROM ($5, $6, $7, $8)) THEN RETURN 6; END IF;
                IF $4 = 2 AND $5 IS NULL AND saved.relay_host IS NULL THEN RETURN 4; END IF;
                IF $9 IS NOT NULL AND ($5 IS NULL OR $6 IS NULL OR $7 IS NULL OR $8 IS NULL OR $10 IS NULL) THEN RETURN 5; END IF;
                IF saved.tenant_id IS NULL THEN
                    INSERT INTO __SCHEMA__.email_transport_configurations (tenant_id, selected_kind, relay_host, relay_port,
                        relay_tls, relay_username, relay_secret, relay_key_id, relay_credential_revision, return_path_mode,
                        retry_window_hours, revision)
                    VALUES ($1, $4, $5, $6, $7, $8, $9, $10, CASE WHEN $9 IS NULL THEN NULL ELSE 1 END, $11, $12, 1);
                ELSE
                    UPDATE __SCHEMA__.email_transport_configurations c SET selected_kind = $4, return_path_mode = $11,
                        retry_window_hours = $12, revision = $13 + 1, updated_at = clock_timestamp(),
                        relay_host = COALESCE($5, c.relay_host), relay_port = COALESCE($6, c.relay_port),
                        relay_tls = COALESCE($7, c.relay_tls), relay_username = COALESCE($8, c.relay_username),
                        relay_secret = COALESCE($9, c.relay_secret), relay_key_id = COALESCE($10, c.relay_key_id),
                        relay_credential_revision = CASE WHEN $9 IS NULL THEN c.relay_credential_revision ELSE $13 + 1 END
                    WHERE c.tenant_id = $1;
                END IF;
                INSERT INTO __SCHEMA__.email_transport_audit (tenant_id, actor_tenant_id, actor_administrator_id, action, selected_kind)
                VALUES ($1, $1, $2, 'transport.saved', $4);
                RETURN 0;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_transport_save(uuid, uuid, bigint, smallint, text, integer, smallint, text, bytea, text, smallint, integer, bigint) FROM PUBLIC;

        -- 0 go ahead, 1 forbidden, 8 too many.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_transport_test_reserve(uuid, uuid, bigint) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF NOT __SCHEMA__.rystem_transport_admin($1, $2, $3) THEN RETURN 1; END IF;
                IF NOT __SCHEMA__.rystem_transport_test_slot($1) THEN RETURN 8; END IF;
                INSERT INTO __SCHEMA__.email_transport_audit (tenant_id, actor_tenant_id, actor_administrator_id, action)
                VALUES ($1, $1, $2, 'transport.tested');
                RETURN 0;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_transport_test_reserve(uuid, uuid, bigint) FROM PUBLIC;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_transport_secret(uuid, uuid, bigint)
            RETURNS TABLE (relay_host text, relay_port integer, relay_tls smallint, relay_username text,
                relay_secret bytea, relay_key_id text, relay_credential_revision bigint)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT c.relay_host, c.relay_port, c.relay_tls, c.relay_username, c.relay_secret, c.relay_key_id,
                c.relay_credential_revision
            FROM __SCHEMA__.email_transport_configurations c
            WHERE c.tenant_id = $1 AND c.relay_secret IS NOT NULL AND __SCHEMA__.rystem_transport_admin($1, $2, $3)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_transport_secret(uuid, uuid, bigint) FROM PUBLIC;

        -- status: 0 found, 1 forbidden, 7 no such organization.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_transport_policy_read(uuid, uuid, bigint, uuid)
            RETURNS TABLE (status integer, allow_platform_relay boolean, allow_tenant_relay boolean, allow_direct boolean,
                revision bigint, selected_kind smallint)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT CASE WHEN NOT __SCHEMA__.rystem_platform_admin($1, $2, $3) THEN 1 WHEN t.id IS NULL THEN 7 ELSE 0 END,
                COALESCE(p.allow_platform_relay, true), COALESCE(p.allow_tenant_relay, true), COALESCE(p.allow_direct, false),
                COALESCE(p.revision, 0), c.selected_kind
            FROM (SELECT 1) one
            LEFT JOIN __SCHEMA__.tenants t ON t.id = $4 AND __SCHEMA__.rystem_platform_admin($1, $2, $3)
            LEFT JOIN __SCHEMA__.email_transport_policies p ON p.tenant_id = t.id
            LEFT JOIN __SCHEMA__.email_transport_configurations c ON c.tenant_id = t.id
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_platform_transport_policy_read(uuid, uuid, bigint, uuid) FROM PUBLIC;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_transport_policy_save(uuid, uuid, bigint, uuid, boolean,
            boolean, boolean, bigint) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE current_revision bigint;
            BEGIN
                IF NOT __SCHEMA__.rystem_platform_admin($1, $2, $3) THEN RETURN 1; END IF;
                -- Direct delivery does not exist yet, so it can never be allowed.
                IF $5 IS NULL OR $6 IS NULL OR $7 IS DISTINCT FROM false OR $8 IS NULL OR $8 < 0 THEN RETURN 5; END IF;
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $4 FOR SHARE;
                IF NOT FOUND THEN RETURN 7; END IF;
                PERFORM pg_advisory_xact_lock(hashtextextended('rystem.transport.policy:' || $4::text, 0));
                SELECT p.revision INTO current_revision FROM __SCHEMA__.email_transport_policies p WHERE p.tenant_id = $4 FOR UPDATE;
                IF COALESCE(current_revision, 0) <> $8 THEN RETURN 2; END IF;
                INSERT INTO __SCHEMA__.email_transport_policies (tenant_id, allow_platform_relay, allow_tenant_relay, allow_direct, revision)
                VALUES ($4, $5, $6, $7, $8 + 1)
                ON CONFLICT (tenant_id) DO UPDATE SET allow_platform_relay = $5, allow_tenant_relay = $6, allow_direct = $7,
                    revision = $8 + 1, updated_at = clock_timestamp();
                INSERT INTO __SCHEMA__.email_transport_audit (tenant_id, actor_tenant_id, actor_administrator_id, action)
                VALUES ($4, $1, $2, 'policy.saved');
                RETURN 0;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_platform_transport_policy_save(uuid, uuid, bigint, uuid, boolean, boolean, boolean, bigint) FROM PUBLIC;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_relay_read(uuid, uuid, bigint)
            RETURNS TABLE (relay_host text, relay_port integer, relay_tls smallint, relay_username text,
                return_path_mode smallint, revision bigint)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT r.relay_host, r.relay_port, r.relay_tls, r.relay_username, COALESCE(r.return_path_mode, 1::smallint),
                COALESCE(r.revision, 0)
            FROM (SELECT 1) one LEFT JOIN __SCHEMA__.email_platform_relay r ON r.singleton
            WHERE __SCHEMA__.rystem_platform_admin($1, $2, $3)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_platform_relay_read(uuid, uuid, bigint) FROM PUBLIC;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_relay_save(uuid, uuid, bigint, text, integer, smallint,
            text, bytea, text, smallint, bigint) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE saved __SCHEMA__.email_platform_relay%ROWTYPE;
            BEGIN
                IF NOT __SCHEMA__.rystem_platform_admin($1, $2, $3) THEN RETURN 1; END IF;
                IF $4 IS NULL OR $5 IS NULL OR $6 IS NULL OR $7 IS NULL OR $10 IS DISTINCT FROM 1 OR $11 IS NULL OR $11 < 0
                    OR ($8 IS NULL) <> ($9 IS NULL) THEN RETURN 5; END IF;
                PERFORM pg_advisory_xact_lock(hashtextextended('rystem.transport.platform', 0));
                SELECT r.* INTO saved FROM __SCHEMA__.email_platform_relay r WHERE r.singleton FOR UPDATE;
                IF COALESCE(saved.revision, 0) <> $11 THEN RETURN 2; END IF;
                IF $8 IS NULL AND (saved.relay_secret IS NULL
                        OR (saved.relay_host, saved.relay_port, saved.relay_tls, saved.relay_username)
                            IS DISTINCT FROM ($4, $5, $6, $7)) THEN RETURN 6; END IF;
                IF saved.singleton IS NULL THEN
                    INSERT INTO __SCHEMA__.email_platform_relay (relay_host, relay_port, relay_tls, relay_username,
                        relay_secret, relay_key_id, relay_credential_revision, return_path_mode, revision)
                    VALUES ($4, $5, $6, $7, $8, $9, 1, $10, 1);
                ELSE
                    UPDATE __SCHEMA__.email_platform_relay r SET relay_host = $4, relay_port = $5, relay_tls = $6,
                        relay_username = $7, relay_secret = COALESCE($8, r.relay_secret),
                        relay_key_id = COALESCE($9, r.relay_key_id),
                        relay_credential_revision = CASE WHEN $8 IS NULL THEN r.relay_credential_revision ELSE $11 + 1 END,
                        return_path_mode = $10, revision = $11 + 1, updated_at = clock_timestamp()
                    WHERE r.singleton;
                END IF;
                INSERT INTO __SCHEMA__.email_transport_audit (actor_tenant_id, actor_administrator_id, action)
                VALUES ($1, $2, 'platform_relay.saved');
                RETURN 0;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_platform_relay_save(uuid, uuid, bigint, text, integer, smallint, text, bytea, text, smallint, bigint) FROM PUBLIC;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_relay_test_reserve(uuid, uuid, bigint) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF NOT __SCHEMA__.rystem_platform_admin($1, $2, $3) THEN RETURN 1; END IF;
                IF NOT __SCHEMA__.rystem_transport_test_slot('00000000-0000-0000-0000-000000000000') THEN RETURN 8; END IF;
                INSERT INTO __SCHEMA__.email_transport_audit (actor_tenant_id, actor_administrator_id, action)
                VALUES ($1, $2, 'platform_relay.tested');
                RETURN 0;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_platform_relay_test_reserve(uuid, uuid, bigint) FROM PUBLIC;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_relay_secret(uuid, uuid, bigint)
            RETURNS TABLE (relay_host text, relay_port integer, relay_tls smallint, relay_username text,
                relay_secret bytea, relay_key_id text, relay_credential_revision bigint)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT r.relay_host, r.relay_port, r.relay_tls, r.relay_username, r.relay_secret, r.relay_key_id,
                r.relay_credential_revision
            FROM __SCHEMA__.email_platform_relay r
            WHERE r.singleton AND __SCHEMA__.rystem_platform_admin($1, $2, $3)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_platform_relay_secret(uuid, uuid, bigint) FROM PUBLIC;
        """;
}
