namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration060
{
    internal const string Sql = """
        -- A DNS worker saving an outcome locked the domain, through its foreign keys, before the organization. A portal
        -- request locks them the other way round, and the two deadlocked.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_dns_provision_complete(uuid, uuid, uuid, text, jsonb)
            RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE done __SCHEMA__.email_dns_operations%ROWTYPE; resource text; reported jsonb;
            BEGIN
                -- The organization first, as the portal does; the rows written below refer to the domain before it.
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 FOR KEY SHARE;
                IF $4 IS NULL OR $4 NOT IN ('applied', 'partially_applied', 'conflict', 'failed', 'uncertain', 'cancelled')
                    OR $5 IS NULL OR jsonb_typeof($5) <> 'array' THEN RETURN false; END IF;
                SELECT c.zone_resource INTO resource FROM __SCHEMA__.email_dns_operations o
                JOIN __SCHEMA__.email_dns_connections c ON c.tenant_id = o.tenant_id AND c.id = o.connection_id
                WHERE o.tenant_id = $1 AND o.id = $2;
                SELECT COALESCE(jsonb_agg(CASE WHEN r.value->>'state' = 'Applied' THEN r.value || jsonb_build_object('released',
                    (SELECT COALESCE(jsonb_agg(x.value), '[]'::jsonb) FROM jsonb_array_elements_text(r.value->'removed') x
                    WHERE EXISTS (SELECT 1 FROM __SCHEMA__.email_dns_owned_values v WHERE v.tenant_id = $1
                        AND lower(v.zone_resource) = lower(resource) AND v.name = r.value->>'name' AND v.type = r.value->>'type'
                        AND (v.value = x.value OR v.type = 'Mx' AND lower(v.value) = lower(x.value)))))
                    ELSE r.value END ORDER BY r.ordinality), '[]'::jsonb)
                INTO reported FROM jsonb_array_elements($5) WITH ORDINALITY r;
                UPDATE __SCHEMA__.email_dns_operations o SET state = $4, results = reported, completed_at = clock_timestamp(),
                    lease_id = NULL, lease_until = NULL
                WHERE o.tenant_id = $1 AND o.id = $2 AND o.lease_id = $3 AND o.state = 'applying'
                    AND o.lease_until > clock_timestamp()
                RETURNING o.* INTO done;
                IF NOT FOUND THEN RETURN false; END IF;
                DELETE FROM __SCHEMA__.email_dns_owned_values v
                USING jsonb_array_elements($5) r, jsonb_array_elements_text(r.value->'removed') x
                WHERE r.value->>'state' = 'Applied' AND v.tenant_id = $1 AND lower(v.zone_resource) = lower(resource)
                    AND v.name = r.value->>'name' AND v.type = r.value->>'type'
                    AND (v.value = x.value OR v.type = 'Mx' AND lower(v.value) = lower(x.value));
                INSERT INTO __SCHEMA__.email_dns_owned_values (tenant_id, domain_id, zone_resource, name, type, value, operation_id)
                SELECT $1, done.domain_id, resource, r.value->>'name', r.value->>'type', x.value, $2
                FROM jsonb_array_elements($5) r, jsonb_array_elements_text(
                    CASE WHEN jsonb_typeof(r.value->'owned') = 'array' THEN r.value->'owned' ELSE r.value->'added' END) x
                WHERE r.value->>'state' = 'Applied'
                ON CONFLICT (tenant_id, lower(zone_resource), name, type, md5(value)) DO NOTHING;
                INSERT INTO __SCHEMA__.email_dns_audit (tenant_id, subject_id, action) VALUES ($1, $2, 'operation.completed');
                RETURN true;
            END
            $function$;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_dns_drift_complete(uuid, uuid, text, uuid, text, jsonb)
            RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE item jsonb; previous text; current text;
            BEGIN
                -- The organization first, as the portal does; the rows written below refer to the domain before it.
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 FOR KEY SHARE;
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
        """;
}
