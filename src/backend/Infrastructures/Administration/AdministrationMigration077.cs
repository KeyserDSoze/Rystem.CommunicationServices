namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration077
{
    internal const string Sql = """
        -- The attachment and scan policy of an organization (001-US-04, ADR 0282). No row is the platform's ceilings
        -- and required scanning.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_attachment_policies (
            tenant_id uuid PRIMARY KEY REFERENCES __SCHEMA__.tenants(id) ON DELETE CASCADE,
            malware_scan text NOT NULL CHECK (malware_scan IN ('off','required')),
            max_attachments integer NOT NULL CHECK (max_attachments BETWEEN 0 AND 20),
            max_attachment_bytes bigint NOT NULL CHECK (max_attachment_bytes BETWEEN 1 AND 52428800),
            max_total_bytes bigint NOT NULL CHECK (max_total_bytes BETWEEN 1 AND 52428800),
            version bigint NOT NULL CHECK (version > 0),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            CHECK (max_attachment_bytes <= max_total_bytes)
        );
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_attachment_policy_audit (
            tenant_id uuid NOT NULL,
            version bigint NOT NULL,
            actor_administrator_id uuid NOT NULL,
            at timestamptz NOT NULL DEFAULT clock_timestamp(),
            malware_scan text NOT NULL,
            max_attachments integer NOT NULL,
            max_attachment_bytes bigint NOT NULL,
            max_total_bytes bigint NOT NULL,
            PRIMARY KEY (tenant_id, version)
        );
        REVOKE ALL ON __SCHEMA__.email_attachment_policies, __SCHEMA__.email_attachment_policy_audit FROM PUBLIC;
        ALTER TABLE __SCHEMA__.email_attachment_policies ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.email_attachment_policies;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_attachment_policies
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        ALTER TABLE __SCHEMA__.email_attachment_policy_audit ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.email_attachment_policy_audit;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_attachment_policy_audit
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);

        -- The policy in force, for the functions that enforce it.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_attachment_policy(uuid)
            RETURNS TABLE (malware_scan text, max_attachments integer, max_attachment_bytes bigint, max_total_bytes bigint,
                version bigint)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT COALESCE(p.malware_scan, 'required'), COALESCE(p.max_attachments, 20),
                    COALESCE(p.max_attachment_bytes, 52428800::bigint), COALESCE(p.max_total_bytes, 52428800::bigint),
                    COALESCE(p.version, 0::bigint)
                FROM (SELECT 1) one LEFT JOIN __SCHEMA__.email_attachment_policies p ON p.tenant_id = $1
            $function$;

        -- organization, actor, version. Null for anybody but a ready administrator of it.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_admin_attachment_policy(uuid, uuid, bigint) RETURNS jsonb
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT jsonb_build_object('malwareScan', p.malware_scan, 'maxAttachmentsPerMessage', p.max_attachments,
                    'maxBytesPerAttachment', p.max_attachment_bytes, 'maxTotalBytesPerMessage', p.max_total_bytes,
                    'version', p.version)
                FROM __SCHEMA__.rystem_attachment_policy($1) p
                WHERE __SCHEMA__.rystem_transport_admin($1, $2, $3)
            $function$;

        -- organization, actor, version, expected version, scan, count, per attachment, total.
        -- 0 forbidden, 1 done, 4 invalid, 5 version conflict.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_admin_attachment_policy_save(uuid, uuid, bigint, bigint, text,
            integer, bigint, bigint) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE kept bigint;
            BEGIN
                IF NOT __SCHEMA__.rystem_transport_admin($1, $2, $3) THEN RETURN 0; END IF;
                IF $4 IS NULL OR $4 < 0 OR $5 IS NULL OR $5 NOT IN ('off','required') OR $6 IS NULL OR $6 NOT BETWEEN 0 AND 20
                    OR $7 IS NULL OR $8 IS NULL OR $7 < 1 OR $8 > 52428800 OR $7 > $8 THEN RETURN 4; END IF;
                IF $4 = 0 THEN
                    INSERT INTO __SCHEMA__.email_attachment_policies(tenant_id, malware_scan, max_attachments,
                            max_attachment_bytes, max_total_bytes, version)
                        VALUES ($1, $5, $6, $7, $8, 1) ON CONFLICT (tenant_id) DO NOTHING RETURNING version INTO kept;
                ELSE
                    UPDATE __SCHEMA__.email_attachment_policies p SET malware_scan = $5, max_attachments = $6,
                            max_attachment_bytes = $7, max_total_bytes = $8, version = p.version + 1,
                            updated_at = clock_timestamp()
                        WHERE p.tenant_id = $1 AND p.version = $4 RETURNING p.version INTO kept;
                END IF;
                IF kept IS NULL THEN RETURN 5; END IF;
                INSERT INTO __SCHEMA__.email_attachment_policy_audit(tenant_id, version, actor_administrator_id,
                        malware_scan, max_attachments, max_attachment_bytes, max_total_bytes)
                    VALUES ($1, kept, $2, $5, $6, $7, $8);
                RETURN 1;
            END
            $function$;

        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_attachment_policy(uuid),
            __SCHEMA__.rystem_admin_attachment_policy(uuid, uuid, bigint),
            __SCHEMA__.rystem_admin_attachment_policy_save(uuid, uuid, bigint, bigint, text, integer, bigint, bigint)
            FROM PUBLIC;
        """;
}
