namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration054
{
    internal const string Sql = """
        -- Scheduled comparison of published records with the zone and public DNS (005-FR-023). Zone resources are
        -- stored lower-case. Only the worker's functions write; organizations read their own rows.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_dns_drift_checks (
            tenant_id uuid NOT NULL,
            domain_id uuid NOT NULL,
            zone_resource text NOT NULL CHECK (length(zone_resource) BETWEEN 1 AND 500),
            next_at timestamptz NOT NULL,
            checked_at timestamptz,
            result text CHECK (result IN ('success', 'unauthorized', 'zone_not_found', 'conflict', 'rate_limited',
                'unavailable', 'uncertain')),
            lease_id uuid,
            lease_until timestamptz,
            PRIMARY KEY (tenant_id, domain_id, zone_resource),
            FOREIGN KEY (tenant_id, domain_id) REFERENCES __SCHEMA__.email_domains(tenant_id, id)
        );
        CREATE INDEX IF NOT EXISTS email_dns_drift_checks_due ON __SCHEMA__.email_dns_drift_checks(next_at);

        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_dns_observations (
            tenant_id uuid NOT NULL,
            domain_id uuid NOT NULL,
            zone_resource text NOT NULL,
            name text NOT NULL,
            type text NOT NULL CHECK (type IN ('Txt', 'Mx')),
            state text NOT NULL CHECK (state IN ('ok', 'missing', 'changed', 'not_published')),
            observed jsonb NOT NULL CHECK (jsonb_typeof(observed) = 'array' AND octet_length(observed::text) <= 32768),
            since timestamptz NOT NULL,
            checked_at timestamptz NOT NULL,
            PRIMARY KEY (tenant_id, domain_id, zone_resource, name, type),
            FOREIGN KEY (tenant_id, domain_id) REFERENCES __SCHEMA__.email_domains(tenant_id, id)
        );

        ALTER TABLE __SCHEMA__.email_dns_drift_checks ENABLE ROW LEVEL SECURITY;
        ALTER TABLE __SCHEMA__.email_dns_observations ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_read ON __SCHEMA__.email_dns_drift_checks;
        CREATE POLICY tenant_read ON __SCHEMA__.email_dns_drift_checks FOR SELECT
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        DROP POLICY IF EXISTS tenant_read ON __SCHEMA__.email_dns_observations;
        CREATE POLICY tenant_read ON __SCHEMA__.email_dns_observations FOR SELECT
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        REVOKE ALL ON __SCHEMA__.email_dns_drift_checks, __SCHEMA__.email_dns_observations FROM PUBLIC;

        ALTER TABLE __SCHEMA__.email_dns_audit DROP CONSTRAINT IF EXISTS email_dns_audit_action_check;
        ALTER TABLE __SCHEMA__.email_dns_audit ADD CONSTRAINT email_dns_audit_action_check CHECK (action IN (
            'connection.created', 'connection.checked', 'connection.credential_replaced', 'connection.revoked',
            'zone_grant.created', 'zone_grant.revoked', 'plan.applied', 'plan.rollback_applied', 'operation.completed',
            'drift.detected', 'drift.resolved'));

        -- One domain due for comparison. The first is an hour after publishing, then every six hours. It counts
        -- against the organization's provider budget and waits a minute when that is used up.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_dns_drift_claim()
            RETURNS TABLE (tenant_id uuid, domain_id uuid, lease_id uuid, domain_name text, provider smallint,
                credential_kind smallint, connection_id uuid, zone_resource text, zone_name text, record_types text[],
                directory_id uuid, application_id uuid, secret_key_id text, secret_envelope bytea, connection_status text,
                zone_assigned boolean, published text)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            #variable_conflict use_column
            DECLARE picked __SCHEMA__.email_dns_drift_checks%ROWTYPE; chosen __SCHEMA__.email_dns_connections%ROWTYPE;
                lease uuid := gen_random_uuid();
            BEGIN
                INSERT INTO __SCHEMA__.email_dns_drift_checks (tenant_id, domain_id, zone_resource, next_at)
                SELECT v.tenant_id, v.domain_id, lower(v.zone_resource), max(v.created_at) + interval '1 hour'
                FROM __SCHEMA__.email_dns_owned_values v
                WHERE NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_dns_drift_checks c WHERE c.tenant_id = v.tenant_id
                    AND c.domain_id = v.domain_id AND c.zone_resource = lower(v.zone_resource))
                GROUP BY v.tenant_id, v.domain_id, lower(v.zone_resource)
                LIMIT 100
                ON CONFLICT DO NOTHING;
                SELECT c.* INTO picked FROM __SCHEMA__.email_dns_drift_checks c
                JOIN __SCHEMA__.email_domains d ON d.tenant_id = c.tenant_id AND d.id = c.domain_id
                JOIN __SCHEMA__.tenants t ON t.id = c.tenant_id
                WHERE c.next_at <= clock_timestamp() AND (c.lease_until IS NULL OR c.lease_until < clock_timestamp())
                    AND t.active AND d.enabled AND NOT d.retired
                    AND EXISTS (SELECT 1 FROM __SCHEMA__.email_dns_connections x WHERE x.tenant_id = c.tenant_id
                        AND lower(x.zone_resource) = c.zone_resource AND x.status = 'active')
                    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_dns_operations o WHERE o.tenant_id = c.tenant_id
                        AND o.domain_id = c.domain_id AND o.state IN ('pending', 'applying'))
                ORDER BY c.next_at LIMIT 1 FOR UPDATE OF c SKIP LOCKED;
                IF NOT FOUND THEN RETURN; END IF;
                -- What is no longer published is forgotten.
                DELETE FROM __SCHEMA__.email_dns_observations s
                WHERE s.tenant_id = picked.tenant_id AND s.domain_id = picked.domain_id AND s.zone_resource = picked.zone_resource
                    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_dns_owned_values v WHERE v.tenant_id = s.tenant_id
                        AND v.domain_id = s.domain_id AND lower(v.zone_resource) = s.zone_resource AND v.name = s.name
                        AND v.type = s.type);
                IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_dns_owned_values v WHERE v.tenant_id = picked.tenant_id
                    AND v.domain_id = picked.domain_id AND lower(v.zone_resource) = picked.zone_resource) THEN
                    DELETE FROM __SCHEMA__.email_dns_drift_checks c WHERE c.tenant_id = picked.tenant_id
                        AND c.domain_id = picked.domain_id AND c.zone_resource = picked.zone_resource;
                    RETURN;
                END IF;
                INSERT INTO __SCHEMA__.email_dns_provider_budget AS budget (tenant_id, started_at, calls)
                VALUES (picked.tenant_id, clock_timestamp(), 2)
                ON CONFLICT (tenant_id) DO UPDATE SET
                    started_at = CASE WHEN budget.started_at <= clock_timestamp() - interval '1 minute'
                        THEN clock_timestamp() ELSE budget.started_at END,
                    calls = CASE WHEN budget.started_at <= clock_timestamp() - interval '1 minute'
                        THEN 2 ELSE budget.calls + 2 END
                WHERE budget.started_at <= clock_timestamp() - interval '1 minute' OR budget.calls + 2 <= 30;
                IF NOT FOUND THEN
                    UPDATE __SCHEMA__.email_dns_drift_checks c SET next_at = clock_timestamp() + interval '1 minute'
                    WHERE c.tenant_id = picked.tenant_id AND c.domain_id = picked.domain_id
                        AND c.zone_resource = picked.zone_resource;
                    RETURN;
                END IF;
                UPDATE __SCHEMA__.email_dns_drift_checks c SET lease_id = lease,
                    lease_until = clock_timestamp() + interval '5 minutes', next_at = clock_timestamp() + interval '6 hours'
                WHERE c.tenant_id = picked.tenant_id AND c.domain_id = picked.domain_id AND c.zone_resource = picked.zone_resource;
                SELECT x.* INTO chosen FROM __SCHEMA__.email_dns_connections x WHERE x.tenant_id = picked.tenant_id
                    AND lower(x.zone_resource) = picked.zone_resource AND x.status = 'active'
                ORDER BY x.created_at DESC LIMIT 1;
                RETURN QUERY
                SELECT picked.tenant_id, picked.domain_id, lease, d.name, chosen.provider, chosen.credential_kind, chosen.id,
                    chosen.zone_resource, chosen.zone_name, chosen.record_types, chosen.directory_id, chosen.application_id,
                    chosen.secret_key_id, chosen.secret_envelope, chosen.status,
                    EXISTS (SELECT 1 FROM __SCHEMA__.email_dns_zone_grants g WHERE g.tenant_id = picked.tenant_id
                        AND lower(g.zone_resource) = picked.zone_resource AND g.revoked_at IS NULL),
                    (SELECT jsonb_agg(jsonb_build_object('name', v.name, 'type', v.type, 'value', v.value))::text FROM (
                        SELECT o.name, o.type, o.value FROM __SCHEMA__.email_dns_owned_values o
                        WHERE o.tenant_id = picked.tenant_id AND o.domain_id = picked.domain_id
                            AND lower(o.zone_resource) = picked.zone_resource
                        ORDER BY o.created_at DESC LIMIT 100) v)
                FROM __SCHEMA__.email_domains d WHERE d.tenant_id = picked.tenant_id AND d.id = picked.domain_id;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_dns_drift_claim() FROM PUBLIC;

        -- Only the holder of the lease reports. An unreadable zone keeps what was known. Each change of state is
        -- audited once; nothing in the zone is ever changed here.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_dns_drift_complete(uuid, uuid, text, uuid, text, jsonb)
            RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE item jsonb; previous text; current text;
            BEGIN
                IF $5 IS NULL OR $6 IS NULL OR jsonb_typeof($6) <> 'array' OR jsonb_array_length($6) > 100 THEN
                    RETURN false; END IF;
                UPDATE __SCHEMA__.email_dns_drift_checks c SET result = $5, checked_at = clock_timestamp(),
                    lease_id = NULL, lease_until = NULL
                WHERE c.tenant_id = $1 AND c.domain_id = $2 AND c.zone_resource = lower($3) AND c.lease_id = $4;
                IF NOT FOUND THEN RETURN false; END IF;
                IF $5 <> 'success' THEN RETURN true; END IF;
                FOR item IN SELECT value FROM jsonb_array_elements($6) LOOP
                    previous := NULL;
                    SELECT s.state INTO previous FROM __SCHEMA__.email_dns_observations s WHERE s.tenant_id = $1
                        AND s.domain_id = $2 AND s.zone_resource = lower($3) AND s.name = item->>'name'
                        AND s.type = item->>'type';
                    current := item->>'state';
                    -- The zone is right and public DNS did not answer: only what concerned public DNS stays.
                    IF current IS NULL THEN
                        current := CASE WHEN previous = 'not_published' THEN previous ELSE 'ok' END;
                    END IF;
                    INSERT INTO __SCHEMA__.email_dns_observations AS s (tenant_id, domain_id, zone_resource, name, type,
                        state, observed, since, checked_at)
                    VALUES ($1, $2, lower($3), item->>'name', item->>'type', current, item->'observed', clock_timestamp(),
                        clock_timestamp())
                    ON CONFLICT (tenant_id, domain_id, zone_resource, name, type) DO UPDATE SET
                        since = CASE WHEN s.state = excluded.state THEN s.since ELSE excluded.since END,
                        state = excluded.state, observed = excluded.observed, checked_at = excluded.checked_at;
                    IF current <> COALESCE(previous, 'ok') THEN
                        INSERT INTO __SCHEMA__.email_dns_audit (tenant_id, subject_id, action)
                        VALUES ($1, $2, CASE WHEN current = 'ok' THEN 'drift.resolved' ELSE 'drift.detected' END);
                    END IF;
                END LOOP;
                RETURN true;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_dns_drift_complete(uuid, uuid, text, uuid, text, jsonb) FROM PUBLIC;
        """;
}
