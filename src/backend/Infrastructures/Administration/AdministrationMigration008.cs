namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration008
{
    internal const string Sql = """
        ALTER TABLE __SCHEMA__.tenants ADD COLUMN active boolean NOT NULL DEFAULT true;
        ALTER TABLE __SCHEMA__.organization_audit DROP CONSTRAINT organization_audit_action_check;
        ALTER TABLE __SCHEMA__.organization_audit ADD CONSTRAINT organization_audit_action_check
            CHECK (action IN ('organization.created','organization.renamed','organization.suspended','organization.reactivated'));
        
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_find_username(uuid, text) RETURNS TABLE (tenant_id uuid, id uuid, username text, password_hash text, must_change_password boolean, version bigint, is_bootstrap boolean)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT a.tenant_id, a.id, a.username, a.password_hash, a.must_change_password, a.version, a.is_bootstrap FROM __SCHEMA__.administrators a JOIN __SCHEMA__.tenants t ON t.id = a.tenant_id
            WHERE a.tenant_id = $1 AND a.username = $2 AND a.enabled AND t.active
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_find_username(uuid, text) FROM PUBLIC;
        
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_find_administrator(uuid, uuid) RETURNS TABLE (tenant_id uuid, id uuid, username text, password_hash text, must_change_password boolean, version bigint, is_bootstrap boolean)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT a.tenant_id, a.id, a.username, a.password_hash, a.must_change_password, a.version, a.is_bootstrap FROM __SCHEMA__.administrators a JOIN __SCHEMA__.tenants t ON t.id = a.tenant_id
            WHERE a.tenant_id = $1 AND a.id = $2 AND a.enabled AND t.active
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_find_administrator(uuid, uuid) FROM PUBLIC;
        
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_find_session(bytea) RETURNS TABLE (tenant_id uuid, id uuid, username text, password_hash text, must_change_password boolean, version bigint, is_bootstrap boolean)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT a.tenant_id, a.id, a.username, ''::text, a.must_change_password, a.version, a.is_bootstrap
            FROM __SCHEMA__.admin_sessions s JOIN __SCHEMA__.administrators a
                ON a.tenant_id = s.tenant_id AND a.id = s.administrator_id AND a.version = s.credential_version
            JOIN __SCHEMA__.tenants t ON t.id = a.tenant_id
            WHERE s.token_digest = $1 AND s.expires_at > now() AND a.enabled AND t.active
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_find_session(bytea) FROM PUBLIC;
        
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_create_session(bytea, uuid, uuid, bigint) RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                PERFORM t.id FROM __SCHEMA__.tenants t WHERE t.id = $2 AND t.active FOR SHARE;
                IF NOT FOUND THEN RETURN false; END IF;
                DELETE FROM __SCHEMA__.admin_sessions WHERE expires_at <= now();
                INSERT INTO __SCHEMA__.admin_sessions(token_digest, tenant_id, administrator_id, credential_version, expires_at)
                SELECT $1, a.tenant_id, a.id, a.version, now() + interval '8 hours'
                FROM __SCHEMA__.administrators a
                WHERE a.tenant_id = $2 AND a.id = $3 AND a.version = $4 AND a.enabled;
                RETURN FOUND;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_create_session(bytea, uuid, uuid, bigint) FROM PUBLIC;
        
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_replace_password(uuid, uuid, bigint, text) RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                PERFORM t.id FROM __SCHEMA__.tenants t WHERE t.id = $1 AND t.active FOR SHARE;
                IF NOT FOUND THEN RETURN false; END IF;
                UPDATE __SCHEMA__.administrators SET password_hash = $4, must_change_password = false, version = version + 1
                WHERE tenant_id = $1 AND id = $2 AND version = $3 AND enabled;
                IF NOT FOUND THEN RETURN false; END IF;
                INSERT INTO __SCHEMA__.administrator_audit(id, tenant_id, actor_administrator_id, target_administrator_id, action)
                VALUES (gen_random_uuid(), $1, $2, $2, 'administrator.password_changed');
                RETURN true;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_replace_password(uuid, uuid, bigint, text) FROM PUBLIC;
        
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_list_organizations(uuid, uuid, bigint, uuid, integer) RETURNS TABLE (id uuid, name text, created_at timestamptz, active boolean)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT t.id, t.name, t.created_at, t.active FROM __SCHEMA__.tenants t
            WHERE ($4 IS NULL OR t.id > $4)
                AND EXISTS (SELECT 1 FROM __SCHEMA__.administrators a WHERE a.tenant_id = $1 AND a.id = $2
                    AND a.version = $3 AND a.is_bootstrap AND a.enabled AND NOT a.must_change_password)
            ORDER BY t.id LIMIT LEAST(GREATEST($5, 1), 100)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_list_organizations(uuid, uuid, bigint, uuid, integer) FROM PUBLIC;
        
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_set_organization_active(uuid, uuid, bigint, uuid, boolean) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE previous boolean;
            BEGIN
                -- Protect the platform organization, including against a forged target.
                IF $4 = $1 THEN RETURN 3; END IF;
                SELECT t.active INTO previous FROM __SCHEMA__.tenants t WHERE t.id = $4 FOR UPDATE;
                IF NOT FOUND THEN RETURN 2; END IF;
                PERFORM a.id FROM __SCHEMA__.administrators a
                WHERE a.tenant_id = $1 AND a.id = $2 AND a.version = $3 AND a.is_bootstrap AND a.enabled
                    AND NOT a.must_change_password FOR SHARE;
                IF NOT FOUND THEN RETURN 1; END IF;
                IF EXISTS (SELECT 1 FROM __SCHEMA__.administrators a WHERE a.tenant_id = $4 AND a.is_bootstrap) THEN RETURN 3; END IF;
                IF previous = $5 THEN RETURN 0; END IF;
                UPDATE __SCHEMA__.tenants SET active = $5 WHERE id = $4;
                UPDATE __SCHEMA__.administrators SET version = version + 1 WHERE tenant_id = $4;
                DELETE FROM __SCHEMA__.admin_sessions WHERE tenant_id = $4;
                INSERT INTO __SCHEMA__.organization_audit(id, tenant_id, actor_tenant_id, actor_administrator_id, action)
                VALUES (gen_random_uuid(), $4, $1, $2, CASE WHEN $5 THEN 'organization.reactivated' ELSE 'organization.suspended' END);
                RETURN 0;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_set_organization_active(uuid, uuid, bigint, uuid, boolean) FROM PUBLIC;
        """;
}
