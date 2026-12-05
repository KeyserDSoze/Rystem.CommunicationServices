namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration012
{
    internal const string Sql = """
        ALTER TABLE __SCHEMA__.email_domains ADD COLUMN next_check_at timestamptz NOT NULL DEFAULT now();
        ALTER TABLE __SCHEMA__.email_domains ADD COLUMN lease_id uuid;
        ALTER TABLE __SCHEMA__.email_domains ADD COLUMN lease_until timestamptz;
        ALTER TABLE __SCHEMA__.email_domains ADD CONSTRAINT email_domains_lease_pair CHECK ((lease_id IS NULL) = (lease_until IS NULL));
        UPDATE __SCHEMA__.email_domains SET next_check_at = COALESCE(verified_until - interval '12 hours', now());
        CREATE INDEX email_domains_refresh_due ON __SCHEMA__.email_domains(next_check_at, tenant_id, id)
            WHERE claimed AND enabled AND NOT retired;
        ALTER TABLE __SCHEMA__.email_domain_audit ALTER COLUMN actor_administrator_id DROP NOT NULL;
        ALTER TABLE __SCHEMA__.email_domain_audit DROP CONSTRAINT email_domain_audit_action_check;
        ALTER TABLE __SCHEMA__.email_domain_audit ADD CONSTRAINT email_domain_audit_action_check CHECK (
            (actor_administrator_id IS NOT NULL AND action IN ('domain.registered','domain.verified','domain.proof_missing','domain.disabled','domain.enabled','domain.released'))
            OR (actor_administrator_id IS NULL AND action IN ('domain.refresh_verified','domain.refresh_missing','domain.refresh_unavailable')));
        
        CREATE POLICY administrator_domain_audit_insert ON __SCHEMA__.email_domain_audit AS RESTRICTIVE FOR INSERT
            WITH CHECK (actor_administrator_id IS NOT NULL);

        CREATE FUNCTION __SCHEMA__.rystem_dns_claim()
        RETURNS TABLE (tenant_id uuid, id uuid, name text, txt_value text, lease_id uuid, verification_version bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE target_tenant uuid; target_id uuid;
        BEGIN
            SELECT t.id, d.id INTO target_tenant, target_id
            FROM __SCHEMA__.email_domains d JOIN __SCHEMA__.tenants t ON t.id = d.tenant_id
            WHERE t.active AND d.claimed AND d.enabled AND NOT d.retired
                AND d.next_check_at <= statement_timestamp()
                AND (d.lease_until IS NULL OR d.lease_until <= statement_timestamp())
            ORDER BY d.next_check_at, d.tenant_id, d.id
            LIMIT 1 FOR UPDATE OF t SKIP LOCKED;
            IF NOT FOUND THEN RETURN; END IF;
            RETURN QUERY
                UPDATE __SCHEMA__.email_domains d
                SET lease_id = gen_random_uuid(), lease_until = statement_timestamp() + interval '1 minute',
                    verification_version = d.verification_version + 1
                WHERE d.tenant_id = target_tenant AND d.id = target_id AND d.claimed AND d.enabled AND NOT d.retired
                    AND d.next_check_at <= statement_timestamp()
                    AND (d.lease_until IS NULL OR d.lease_until <= statement_timestamp())
                RETURNING d.tenant_id, d.id, d.name, d.txt_value, d.lease_id, d.verification_version;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_dns_claim() FROM PUBLIC;
        
        CREATE FUNCTION __SCHEMA__.rystem_dns_complete(uuid, uuid, uuid, bigint, integer)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        BEGIN
            IF $5 IS NULL OR $5 NOT IN (0,1,2) THEN RETURN false; END IF;
            PERFORM t.id FROM __SCHEMA__.tenants t WHERE t.id = $1 AND t.active FOR UPDATE;
            IF NOT FOUND THEN RETURN false; END IF;
            UPDATE __SCHEMA__.email_domains d SET
                verified_until = CASE $5 WHEN 1 THEN statement_timestamp() + interval '24 hours'
                    WHEN 0 THEN NULL ELSE d.verified_until END,
                next_check_at = statement_timestamp() + CASE $5 WHEN 1 THEN interval '12 hours'
                    WHEN 0 THEN interval '1 hour' ELSE interval '15 minutes' END,
                lease_id = NULL, lease_until = NULL
            WHERE d.tenant_id = $1 AND d.id = $2 AND d.lease_id = $3 AND d.verification_version = $4
                AND d.lease_until > clock_timestamp() AND d.claimed AND d.enabled AND NOT d.retired;
            IF NOT FOUND THEN RETURN false; END IF;
            INSERT INTO __SCHEMA__.email_domain_audit(id, tenant_id, domain_id, actor_administrator_id, action)
            VALUES (gen_random_uuid(), $1, $2, NULL, CASE $5 WHEN 1 THEN 'domain.refresh_verified'
                WHEN 0 THEN 'domain.refresh_missing' ELSE 'domain.refresh_unavailable' END);
            RETURN true;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_dns_complete(uuid, uuid, uuid, bigint, integer) FROM PUBLIC;
        
        CREATE FUNCTION __SCHEMA__.rystem_dns_tenant_transition() RETURNS trigger
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        BEGIN
            UPDATE __SCHEMA__.email_domains d SET verification_version = d.verification_version + 1,
                lease_id = NULL, lease_until = NULL, next_check_at = statement_timestamp()
            WHERE d.tenant_id = NEW.id AND NOT d.retired;
            RETURN NEW;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_dns_tenant_transition() FROM PUBLIC;
        CREATE TRIGGER dns_tenant_transition AFTER UPDATE OF active ON __SCHEMA__.tenants
        FOR EACH ROW WHEN (OLD.active IS DISTINCT FROM NEW.active)
        EXECUTE FUNCTION __SCHEMA__.rystem_dns_tenant_transition();
        """;
}
