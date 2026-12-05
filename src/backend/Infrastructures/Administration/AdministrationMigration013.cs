namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration013
{
    internal const string Sql = """
        CREATE TABLE __SCHEMA__.email_dns_global_budget (
            singleton boolean PRIMARY KEY CHECK (singleton),
            started_at timestamptz NOT NULL,
            manual_attempts integer NOT NULL CHECK (manual_attempts BETWEEN 0 AND 90),
            worker_attempts integer NOT NULL CHECK (worker_attempts BETWEEN 0 AND 90),
            CHECK (manual_attempts + worker_attempts <= 120)
        );
        INSERT INTO __SCHEMA__.email_dns_global_budget VALUES (true, clock_timestamp(), 0, 0);
        REVOKE ALL ON __SCHEMA__.email_dns_global_budget FROM PUBLIC;

        CREATE FUNCTION __SCHEMA__.rystem_dns_reserve_budget(boolean)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE started timestamptz; manual_count integer; worker_count integer; instant timestamptz;
        BEGIN
            IF $1 IS NULL THEN RETURN false; END IF;
            SELECT b.started_at, b.manual_attempts, b.worker_attempts
                INTO started, manual_count, worker_count
                FROM __SCHEMA__.email_dns_global_budget b WHERE b.singleton FOR UPDATE;
            IF NOT FOUND THEN RETURN false; END IF;
            instant := clock_timestamp();
            IF started <= instant - interval '1 minute' THEN
                started := instant;
                manual_count := 0;
                worker_count := 0;
            END IF;
            IF manual_count + worker_count >= 120 OR ($1 AND manual_count >= 90)
                OR (NOT $1 AND worker_count >= 90) THEN RETURN false; END IF;
            UPDATE __SCHEMA__.email_dns_global_budget SET started_at = started,
                manual_attempts = manual_count + CASE WHEN $1 THEN 1 ELSE 0 END,
                worker_attempts = worker_count + CASE WHEN $1 THEN 0 ELSE 1 END
                WHERE singleton;
            RETURN true;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_dns_reserve_budget(boolean) FROM PUBLIC;

        CREATE FUNCTION __SCHEMA__.rystem_dns_reserve_manual()
        RETURNS boolean LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
            SELECT __SCHEMA__.rystem_dns_reserve_budget(true);
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_dns_reserve_manual() FROM PUBLIC;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_dns_claim()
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
            IF NOT __SCHEMA__.rystem_dns_reserve_budget(false) THEN RETURN; END IF;
            RETURN QUERY
                UPDATE __SCHEMA__.email_domains d
                SET lease_id = gen_random_uuid(), lease_until = clock_timestamp() + interval '1 minute',
                    verification_version = d.verification_version + 1
                WHERE d.tenant_id = target_tenant AND d.id = target_id AND d.claimed AND d.enabled AND NOT d.retired
                    AND d.next_check_at <= statement_timestamp()
                    AND (d.lease_until IS NULL OR d.lease_until <= statement_timestamp())
                RETURNING d.tenant_id, d.id, d.name, d.txt_value, d.lease_id, d.verification_version;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_dns_claim() FROM PUBLIC;
        """;
}
