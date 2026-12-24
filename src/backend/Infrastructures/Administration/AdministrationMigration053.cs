namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration053
{
    internal const string Sql = """
        -- Rollback of an operation as a new plan (005-FR-022).
        ALTER TABLE __SCHEMA__.email_dns_plans ADD COLUMN IF NOT EXISTS rollback_of uuid;
        ALTER TABLE __SCHEMA__.email_dns_audit DROP CONSTRAINT IF EXISTS email_dns_audit_action_check;
        ALTER TABLE __SCHEMA__.email_dns_audit ADD CONSTRAINT email_dns_audit_action_check CHECK (action IN (
            'connection.created', 'connection.checked', 'connection.credential_replaced', 'connection.revoked',
            'zone_grant.created', 'zone_grant.revoked', 'plan.applied', 'plan.rollback_applied', 'operation.completed'));

        -- As in schema 52, and in addition: each applied result keeps which removed values were the platform's own,
        -- and a rollback makes owned again only those, never a value somebody else had written.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_dns_provision_complete(uuid, uuid, uuid, text, jsonb)
            RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE done __SCHEMA__.email_dns_operations%ROWTYPE; resource text; reported jsonb;
            BEGIN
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
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_dns_provision_complete(uuid, uuid, uuid, text, jsonb) FROM PUBLIC;
        """;
}
