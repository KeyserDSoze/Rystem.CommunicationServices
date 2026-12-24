namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration051
{
    internal const string Sql = """
        -- Zones the platform administrator assigned to organizations for the platform's managed identity (005-FR-037).
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_dns_zone_grants (
            id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
            tenant_id uuid NOT NULL REFERENCES __SCHEMA__.tenants(id),
            zone_resource text NOT NULL CHECK (length(zone_resource) BETWEEN 1 AND 500),
            zone_name text NOT NULL CHECK (length(zone_name) BETWEEN 3 AND 253),
            created_by uuid NOT NULL,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            revoked_at timestamptz
        );
        CREATE UNIQUE INDEX IF NOT EXISTS email_dns_zone_grants_zone
            ON __SCHEMA__.email_dns_zone_grants(lower(zone_resource)) WHERE revoked_at IS NULL;
        ALTER TABLE __SCHEMA__.email_dns_zone_grants ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.email_dns_zone_grants;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_dns_zone_grants
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        REVOKE ALL ON __SCHEMA__.email_dns_zone_grants FROM PUBLIC;

        -- status: 0 ok, 1 forbidden. One row without an id when there is nothing to list.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_dns_grant_list(uuid, uuid, bigint)
            RETURNS TABLE (status integer, id uuid, organization_id uuid, organization_name text, zone_resource text,
                zone_name text, created_at timestamptz, revoked_at timestamptz)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT CASE WHEN __SCHEMA__.rystem_platform_admin($1, $2, $3) THEN 0 ELSE 1 END,
                g.id, g.tenant_id, t.name, g.zone_resource, g.zone_name, g.created_at, g.revoked_at
            FROM (SELECT 1) one
            LEFT JOIN __SCHEMA__.email_dns_zone_grants g ON __SCHEMA__.rystem_platform_admin($1, $2, $3)
            LEFT JOIN __SCHEMA__.tenants t ON t.id = g.tenant_id
            ORDER BY (g.revoked_at IS NOT NULL), g.created_at DESC, g.id
            LIMIT 500
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_platform_dns_grant_list(uuid, uuid, bigint) FROM PUBLIC;

        -- status: 0 created, 1 forbidden, 2 the zone is already assigned, 5 invalid, 7 no such organization.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_dns_grant_create(uuid, uuid, bigint, uuid, uuid, text, text)
            RETURNS integer LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF NOT __SCHEMA__.rystem_platform_admin($1, $2, $3) THEN RETURN 1; END IF;
                IF $4 IS NULL OR $5 IS NULL OR $6 IS NULL OR $7 IS NULL THEN RETURN 5; END IF;
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $5 FOR SHARE;
                IF NOT FOUND THEN RETURN 7; END IF;
                INSERT INTO __SCHEMA__.email_dns_zone_grants (id, tenant_id, zone_resource, zone_name, created_by)
                VALUES ($4, $5, $6, $7, $2)
                ON CONFLICT (lower(zone_resource)) WHERE revoked_at IS NULL DO NOTHING;
                IF NOT FOUND THEN RETURN 2; END IF;
                INSERT INTO __SCHEMA__.email_dns_audit (tenant_id, subject_id, actor_tenant_id, actor_administrator_id, action)
                VALUES ($5, $4, $1, $2, 'zone_grant.created');
                RETURN 0;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_platform_dns_grant_create(uuid, uuid, bigint, uuid, uuid, text, text) FROM PUBLIC;

        -- status: 0 revoked, 1 forbidden, 7 no such assignment.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_dns_grant_revoke(uuid, uuid, bigint, uuid)
            RETURNS integer LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE owner uuid; ended timestamptz;
            BEGIN
                IF NOT __SCHEMA__.rystem_platform_admin($1, $2, $3) THEN RETURN 1; END IF;
                SELECT g.tenant_id, g.revoked_at INTO owner, ended FROM __SCHEMA__.email_dns_zone_grants g WHERE g.id = $4 FOR UPDATE;
                IF NOT FOUND THEN RETURN 7; END IF;
                IF ended IS NOT NULL THEN RETURN 0; END IF;
                UPDATE __SCHEMA__.email_dns_zone_grants g SET revoked_at = clock_timestamp() WHERE g.id = $4;
                INSERT INTO __SCHEMA__.email_dns_audit (tenant_id, subject_id, actor_tenant_id, actor_administrator_id, action)
                VALUES (owner, $4, $1, $2, 'zone_grant.revoked');
                RETURN 0;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_platform_dns_grant_revoke(uuid, uuid, bigint, uuid) FROM PUBLIC;
        """;
}
