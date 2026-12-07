namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration024
{
    internal const string Sql = """
        ALTER TABLE __SCHEMA__.tenants ADD COLUMN lifecycle_version bigint NOT NULL DEFAULT 0 CHECK (lifecycle_version>=0);
        CREATE FUNCTION __SCHEMA__.rystem_api_key_tenant_epoch() RETURNS trigger
        LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $function$
        BEGIN
            NEW.lifecycle_version := OLD.lifecycle_version + 1;
            RETURN NEW;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_tenant_epoch() FROM PUBLIC;
        CREATE TRIGGER tenant_lifecycle_epoch BEFORE UPDATE OF active ON __SCHEMA__.tenants
            FOR EACH ROW WHEN (OLD.active IS DISTINCT FROM NEW.active)
            EXECUTE FUNCTION __SCHEMA__.rystem_api_key_tenant_epoch();

        CREATE FUNCTION __SCHEMA__.rystem_api_key_send_snapshot(uuid,uuid,uuid)
        RETURNS TABLE (domain_id uuid, address text, domain_name text, tenant_version bigint,
            sender_version bigint, domain_version bigint, group_id uuid, group_version bigint)
        LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
            SELECT d.id,s.address,d.name,t.lifecycle_version,s.version,d.verification_version,
                chosen.group_id,chosen.group_version
            FROM __SCHEMA__.email_api_keys k
            JOIN __SCHEMA__.tenants t ON t.id=k.tenant_id
            JOIN __SCHEMA__.email_senders s ON s.tenant_id=k.tenant_id AND s.id=$3
            JOIN __SCHEMA__.email_domains d ON d.tenant_id=s.tenant_id AND d.id=s.domain_id
            CROSS JOIN LATERAL (
                SELECT candidate.group_id,candidate.group_version FROM (
                    SELECT 1 AS priority,NULL::uuid AS group_id,NULL::bigint AS group_version
                    FROM __SCHEMA__.email_api_key_grants a
                    WHERE a.tenant_id=k.tenant_id AND a.key_id=k.id AND a.target_kind=1 AND a.target_id=s.id
                    UNION ALL
                    SELECT 2,g.id,g.version
                    FROM __SCHEMA__.email_api_key_grants a
                    JOIN __SCHEMA__.email_sender_groups g ON g.tenant_id=a.tenant_id AND g.id=a.target_id
                    JOIN __SCHEMA__.email_sender_group_members m ON m.tenant_id=g.tenant_id AND m.group_id=g.id
                    WHERE a.tenant_id=k.tenant_id AND a.key_id=k.id AND a.target_kind=2
                        AND g.enabled AND m.sender_id=s.id
                ) candidate ORDER BY candidate.priority,candidate.group_id LIMIT 1
            ) chosen
            WHERE k.tenant_id=$1 AND k.id=$2 AND t.active AND k.revoked_at IS NULL
                AND k.expires_at>clock_timestamp() AND s.enabled AND d.enabled AND d.claimed
                AND NOT d.retired AND d.verified_until>clock_timestamp();
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_send_snapshot(uuid,uuid,uuid) FROM PUBLIC;

        CREATE FUNCTION __SCHEMA__.rystem_api_key_send_current(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint)
        RETURNS boolean
        LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
            SELECT EXISTS (SELECT 1 FROM __SCHEMA__.rystem_api_key_send_snapshot($1,$2,$3) s
                WHERE s.domain_id=$4 AND s.address COLLATE "C"=$5 COLLATE "C"
                    AND s.domain_name COLLATE "C"=$6 COLLATE "C"
                    AND s.tenant_version=$7 AND s.sender_version=$8 AND s.domain_version=$9
                    AND s.group_id IS NOT DISTINCT FROM $10 AND s.group_version IS NOT DISTINCT FROM $11);
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_send_current(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint) FROM PUBLIC;
        """;
}
