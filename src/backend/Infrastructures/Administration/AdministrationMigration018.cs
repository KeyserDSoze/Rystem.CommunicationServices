namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration018
{
    internal const string Sql = """
        ALTER TABLE __SCHEMA__.email_dkim_keys ADD COLUMN refresh_next_at timestamptz NOT NULL DEFAULT clock_timestamp();
        ALTER TABLE __SCHEMA__.email_dkim_keys ADD COLUMN refresh_lease_until timestamptz;
        ALTER TABLE __SCHEMA__.email_dkim_keys ADD COLUMN refresh_domain_version bigint CHECK (refresh_domain_version >= 0);
        CREATE INDEX email_dkim_refresh_due ON __SCHEMA__.email_dkim_keys(refresh_next_at,tenant_id,domain_id)
            WHERE lifecycle_state='active';
        ALTER TABLE __SCHEMA__.email_dkim_audit ALTER COLUMN actor_administrator_id DROP NOT NULL;
        ALTER TABLE __SCHEMA__.email_dkim_audit DROP CONSTRAINT email_dkim_audit_action_check;
        ALTER TABLE __SCHEMA__.email_dkim_audit ADD CONSTRAINT email_dkim_audit_action_check CHECK (
            (actor_administrator_id IS NOT NULL AND action IN ('dkim.created','dkim.publication_verified',
                'dkim.publication_missing','dkim.publication_unavailable','dkim.activated','dkim.retiring','dkim.revoked'))
            OR (actor_administrator_id IS NULL AND action IN ('dkim.refresh_verified','dkim.refresh_missing','dkim.refresh_unavailable')));
        CREATE POLICY dkim_admin_audit_insert ON __SCHEMA__.email_dkim_audit AS RESTRICTIVE FOR INSERT
            WITH CHECK (actor_administrator_id IS NOT NULL);

        CREATE FUNCTION __SCHEMA__.rystem_dns_dkim_claim()
        RETURNS TABLE (tenant_id uuid, domain_id uuid, key_id uuid, domain_name text, public_key text,
            domain_version bigint, publication_version bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE target_tenant uuid; target_domain uuid; target_key uuid;
        BEGIN
            SELECT t.id,d.id,k.id INTO target_tenant,target_domain,target_key
            FROM __SCHEMA__.tenants t
            JOIN __SCHEMA__.email_domains d ON d.tenant_id=t.id
            JOIN __SCHEMA__.email_dkim_keys k ON k.tenant_id=d.tenant_id AND k.domain_id=d.id
            WHERE t.active AND d.claimed AND d.enabled AND NOT d.retired AND d.verified_until>clock_timestamp()
                AND d.lease_id IS NULL AND k.lifecycle_state='active'
                AND (k.refresh_next_at<=clock_timestamp() OR k.refresh_domain_version IS DISTINCT FROM d.verification_version)
                AND (k.refresh_lease_until IS NULL OR k.refresh_lease_until<=clock_timestamp())
            ORDER BY k.refresh_next_at,k.tenant_id,k.domain_id,k.id
            LIMIT 1 FOR UPDATE OF t SKIP LOCKED;
            IF NOT FOUND THEN RETURN; END IF;
            IF NOT __SCHEMA__.rystem_dns_reserve_budget(false) THEN RETURN; END IF;
            RETURN QUERY
                UPDATE __SCHEMA__.email_dkim_keys k SET
                    refresh_lease_until=clock_timestamp()+interval '1 minute',
                    refresh_domain_version=d.verification_version,
                    refresh_next_at=clock_timestamp(),
                    publication_version=k.publication_version+1
                FROM __SCHEMA__.email_domains d
                WHERE k.tenant_id=target_tenant AND k.domain_id=target_domain AND k.id=target_key
                    AND d.tenant_id=k.tenant_id AND d.id=k.domain_id
                    AND d.claimed AND d.enabled AND NOT d.retired AND d.verified_until>clock_timestamp()
                    AND d.lease_id IS NULL AND k.lifecycle_state='active'
                    AND (k.refresh_next_at<=clock_timestamp() OR k.refresh_domain_version IS DISTINCT FROM d.verification_version)
                    AND (k.refresh_lease_until IS NULL OR k.refresh_lease_until<=clock_timestamp())
                RETURNING k.tenant_id,k.domain_id,k.id,d.name,k.public_key,d.verification_version,k.publication_version;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_dns_dkim_claim() FROM PUBLIC;

        CREATE FUNCTION __SCHEMA__.rystem_dns_dkim_complete(uuid,uuid,uuid,bigint,bigint,integer)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        BEGIN
            IF $6 IS NULL OR $6 NOT IN (0,1,2) THEN RETURN false; END IF;
            PERFORM t.id FROM __SCHEMA__.tenants t WHERE t.id=$1 AND t.active FOR UPDATE;
            IF NOT FOUND THEN RETURN false; END IF;
            UPDATE __SCHEMA__.email_dkim_keys k SET
                publication_version=k.publication_version+1,
                publication_verified_until=CASE $6 WHEN 1 THEN LEAST(clock_timestamp()+interval '24 hours',d.verified_until)
                    WHEN 0 THEN NULL ELSE k.publication_verified_until END,
                publication_domain_version=CASE $6 WHEN 1 THEN d.verification_version
                    WHEN 0 THEN NULL ELSE k.publication_domain_version END,
                refresh_lease_until=NULL,
                refresh_next_at=clock_timestamp()+CASE $6 WHEN 1 THEN interval '12 hours'
                    WHEN 0 THEN interval '1 hour' ELSE interval '15 minutes' END
            FROM __SCHEMA__.email_domains d
            WHERE k.tenant_id=$1 AND k.domain_id=$2 AND k.id=$3 AND k.lifecycle_state='active'
                AND d.tenant_id=k.tenant_id AND d.id=k.domain_id AND d.verification_version=$4
                AND k.refresh_domain_version=$4 AND k.publication_version=$5 AND k.refresh_lease_until>clock_timestamp()
                AND d.claimed AND d.enabled AND NOT d.retired AND d.verified_until>clock_timestamp() AND d.lease_id IS NULL;
            IF NOT FOUND THEN RETURN false; END IF;
            INSERT INTO __SCHEMA__.email_dkim_audit(id,tenant_id,domain_id,key_id,actor_administrator_id,action)
            VALUES(gen_random_uuid(),$1,$2,$3,NULL,CASE $6 WHEN 1 THEN 'dkim.refresh_verified'
                WHEN 0 THEN 'dkim.refresh_missing' ELSE 'dkim.refresh_unavailable' END);
            RETURN true;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_dns_dkim_complete(uuid,uuid,uuid,bigint,bigint,integer) FROM PUBLIC;
        """;
}
