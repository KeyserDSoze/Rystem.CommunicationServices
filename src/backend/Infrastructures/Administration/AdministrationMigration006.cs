namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration006
{
    internal const string Sql = """
        CREATE FUNCTION __SCHEMA__.rystem_schema_version() RETURNS integer
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT COALESCE(max(version), 0) FROM __SCHEMA__.rystem_schema_migrations
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_schema_version() FROM PUBLIC;
        
        CREATE FUNCTION __SCHEMA__.rystem_find_bootstrap() RETURNS TABLE (tenant_id uuid, id uuid, username text, password_hash text, must_change_password boolean, version bigint, is_bootstrap boolean)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT a.tenant_id, a.id, a.username, a.password_hash, a.must_change_password, a.version, a.is_bootstrap FROM __SCHEMA__.administrators a WHERE a.is_bootstrap AND a.enabled
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_find_bootstrap() FROM PUBLIC;
        
        CREATE FUNCTION __SCHEMA__.rystem_find_username(uuid, text) RETURNS TABLE (tenant_id uuid, id uuid, username text, password_hash text, must_change_password boolean, version bigint, is_bootstrap boolean)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT a.tenant_id, a.id, a.username, a.password_hash, a.must_change_password, a.version, a.is_bootstrap FROM __SCHEMA__.administrators a WHERE a.tenant_id = $1 AND a.username = $2 AND a.enabled
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_find_username(uuid, text) FROM PUBLIC;
        
        CREATE FUNCTION __SCHEMA__.rystem_find_administrator(uuid, uuid) RETURNS TABLE (tenant_id uuid, id uuid, username text, password_hash text, must_change_password boolean, version bigint, is_bootstrap boolean)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT a.tenant_id, a.id, a.username, a.password_hash, a.must_change_password, a.version, a.is_bootstrap FROM __SCHEMA__.administrators a WHERE a.tenant_id = $1 AND a.id = $2 AND a.enabled
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_find_administrator(uuid, uuid) FROM PUBLIC;
        
        CREATE FUNCTION __SCHEMA__.rystem_replace_password(uuid, uuid, bigint, text) RETURNS boolean
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            WITH changed AS (
                UPDATE __SCHEMA__.administrators SET password_hash = $4, must_change_password = false, version = version + 1
                WHERE tenant_id = $1 AND id = $2 AND version = $3 AND enabled RETURNING 1
            ) SELECT EXISTS (SELECT 1 FROM changed)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_replace_password(uuid, uuid, bigint, text) FROM PUBLIC;
        
        CREATE FUNCTION __SCHEMA__.rystem_reserve_attempt(text) RETURNS boolean
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            WITH reserved AS (
                INSERT INTO __SCHEMA__.admin_attempt_windows(bucket, started_at, attempts)
                VALUES ($1, statement_timestamp(), 1)
                ON CONFLICT (bucket) DO UPDATE SET
                    started_at = CASE WHEN admin_attempt_windows.started_at <= statement_timestamp() - interval '1 minute'
                        THEN statement_timestamp() ELSE admin_attempt_windows.started_at END,
                    attempts = CASE WHEN admin_attempt_windows.started_at <= statement_timestamp() - interval '1 minute'
                        THEN 1 ELSE admin_attempt_windows.attempts + 1 END
                WHERE admin_attempt_windows.started_at <= statement_timestamp() - interval '1 minute'
                    OR admin_attempt_windows.attempts < 5
                RETURNING 1
            ) SELECT EXISTS (SELECT 1 FROM reserved)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_reserve_attempt(text) FROM PUBLIC;
        
        CREATE FUNCTION __SCHEMA__.rystem_create_session(bytea, uuid, uuid, bigint) RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                DELETE FROM __SCHEMA__.admin_sessions WHERE expires_at <= now();
                INSERT INTO __SCHEMA__.admin_sessions(token_digest, tenant_id, administrator_id, credential_version, expires_at)
                SELECT $1, a.tenant_id, a.id, a.version, now() + interval '8 hours'
                FROM __SCHEMA__.administrators a
                WHERE a.tenant_id = $2 AND a.id = $3 AND a.version = $4 AND a.enabled;
                RETURN FOUND;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_create_session(bytea, uuid, uuid, bigint) FROM PUBLIC;
        
        CREATE FUNCTION __SCHEMA__.rystem_find_session(bytea) RETURNS TABLE (tenant_id uuid, id uuid, username text, password_hash text, must_change_password boolean, version bigint, is_bootstrap boolean)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT a.tenant_id, a.id, a.username, ''::text, a.must_change_password, a.version, a.is_bootstrap
            FROM __SCHEMA__.admin_sessions s JOIN __SCHEMA__.administrators a
                ON a.tenant_id = s.tenant_id AND a.id = s.administrator_id AND a.version = s.credential_version
            WHERE s.token_digest = $1 AND s.expires_at > now() AND a.enabled
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_find_session(bytea) FROM PUBLIC;
        
        CREATE FUNCTION __SCHEMA__.rystem_revoke_session(bytea) RETURNS void
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DELETE FROM __SCHEMA__.admin_sessions WHERE token_digest = $1
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_revoke_session(bytea) FROM PUBLIC;
        
        CREATE FUNCTION __SCHEMA__.rystem_provision(uuid, uuid, bigint, uuid, uuid, text, text, text) RETURNS timestamptz
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE created timestamptz;
            BEGIN
                PERFORM a.id FROM __SCHEMA__.administrators a
                WHERE a.tenant_id = $1 AND a.id = $2 AND a.version = $3 AND a.is_bootstrap AND a.enabled AND NOT a.must_change_password
                FOR SHARE;
                IF NOT FOUND THEN RETURN NULL; END IF;
                INSERT INTO __SCHEMA__.tenants(id, name) VALUES ($4, $6) RETURNING created_at INTO created;
                INSERT INTO __SCHEMA__.administrators(tenant_id, id, username, password_hash, must_change_password, version, is_bootstrap)
                VALUES ($4, $5, $7, $8, true, 0, false);
                INSERT INTO __SCHEMA__.organization_audit(id, tenant_id, actor_tenant_id, actor_administrator_id, action)
                VALUES (gen_random_uuid(), $4, $1, $2, 'organization.created');
                RETURN created;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_provision(uuid, uuid, bigint, uuid, uuid, text, text, text) FROM PUBLIC;
        """;
}
