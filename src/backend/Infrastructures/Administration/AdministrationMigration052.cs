namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration052
{
    internal const string Sql = """
        -- Previewed plans, their one operation and the values the platform wrote (005-US-03).
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_dns_plans (
            tenant_id uuid NOT NULL,
            id uuid NOT NULL,
            domain_id uuid NOT NULL,
            connection_id uuid NOT NULL,
            actor_administrator_id uuid NOT NULL,
            changes jsonb NOT NULL CHECK (jsonb_typeof(changes) = 'array' AND octet_length(changes::text) <= 262144),
            blocked_reason text CHECK (blocked_reason IN ('name_servers_mismatch', 'name_servers_unverified', 'delegated')),
            created_at timestamptz NOT NULL,
            expires_at timestamptz NOT NULL,
            PRIMARY KEY (tenant_id, id),
            FOREIGN KEY (tenant_id, domain_id) REFERENCES __SCHEMA__.email_domains(tenant_id, id),
            FOREIGN KEY (tenant_id, connection_id) REFERENCES __SCHEMA__.email_dns_connections(tenant_id, id)
        );
        CREATE INDEX IF NOT EXISTS email_dns_plans_created ON __SCHEMA__.email_dns_plans(created_at);

        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_dns_operations (
            tenant_id uuid NOT NULL,
            id uuid NOT NULL,
            plan_id uuid NOT NULL,
            domain_id uuid NOT NULL,
            connection_id uuid NOT NULL,
            actor_administrator_id uuid NOT NULL,
            change_ids uuid[] NOT NULL CHECK (cardinality(change_ids) BETWEEN 1 AND 100),
            state text NOT NULL CHECK (state IN ('pending', 'applying', 'applied', 'partially_applied', 'conflict', 'failed',
                'uncertain', 'cancelled')),
            lease_id uuid,
            lease_until timestamptz,
            results jsonb NOT NULL DEFAULT '[]' CHECK (jsonb_typeof(results) = 'array' AND octet_length(results::text) <= 262144),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            completed_at timestamptz,
            PRIMARY KEY (tenant_id, id),
            UNIQUE (tenant_id, plan_id),
            FOREIGN KEY (tenant_id, plan_id) REFERENCES __SCHEMA__.email_dns_plans(tenant_id, id)
        );
        CREATE INDEX IF NOT EXISTS email_dns_operations_waiting
            ON __SCHEMA__.email_dns_operations(created_at) WHERE state IN ('pending', 'applying');

        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_dns_owned_values (
            tenant_id uuid NOT NULL,
            domain_id uuid NOT NULL,
            zone_resource text NOT NULL,
            name text NOT NULL,
            type text NOT NULL CHECK (type IN ('Txt', 'Mx')),
            value text NOT NULL CHECK (length(value) BETWEEN 1 AND 4096),
            operation_id uuid NOT NULL,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (tenant_id, domain_id) REFERENCES __SCHEMA__.email_domains(tenant_id, id)
        );
        CREATE UNIQUE INDEX IF NOT EXISTS email_dns_owned_values_value
            ON __SCHEMA__.email_dns_owned_values(tenant_id, lower(zone_resource), name, type, md5(value));

        ALTER TABLE __SCHEMA__.email_dns_plans ENABLE ROW LEVEL SECURITY;
        ALTER TABLE __SCHEMA__.email_dns_operations ENABLE ROW LEVEL SECURITY;
        ALTER TABLE __SCHEMA__.email_dns_owned_values ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.email_dns_plans;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_dns_plans
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.email_dns_owned_values;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_dns_owned_values
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        -- An organization submits an operation and may only cancel one nobody has started; a worker reports the outcome.
        DROP POLICY IF EXISTS tenant_read ON __SCHEMA__.email_dns_operations;
        CREATE POLICY tenant_read ON __SCHEMA__.email_dns_operations FOR SELECT
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        DROP POLICY IF EXISTS tenant_submit ON __SCHEMA__.email_dns_operations;
        CREATE POLICY tenant_submit ON __SCHEMA__.email_dns_operations FOR INSERT
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid
                AND state = 'pending' AND lease_id IS NULL AND results = '[]'::jsonb AND completed_at IS NULL);
        DROP POLICY IF EXISTS tenant_cancel ON __SCHEMA__.email_dns_operations;
        CREATE POLICY tenant_cancel ON __SCHEMA__.email_dns_operations FOR UPDATE
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid AND state = 'pending')
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid AND state = 'cancelled');
        REVOKE ALL ON __SCHEMA__.email_dns_plans, __SCHEMA__.email_dns_operations, __SCHEMA__.email_dns_owned_values FROM PUBLIC;

        -- One operation for five minutes. An operation left applying by a stopped worker comes back as recovering.
        -- Plans never submitted are removed after a day, finished operations after 90 days.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_dns_provision_claim()
            RETURNS TABLE (tenant_id uuid, operation_id uuid, lease_id uuid, recovering boolean, domain_name text,
                domain_enabled boolean, domain_verified boolean, provider smallint, credential_kind smallint,
                connection_id uuid, zone_resource text, zone_name text, record_types text[], directory_id uuid,
                application_id uuid, secret_key_id text, secret_envelope bytea, connection_status text,
                zone_assigned boolean, changes jsonb)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            #variable_conflict use_column
            DECLARE picked __SCHEMA__.email_dns_operations%ROWTYPE; lease uuid := gen_random_uuid();
            BEGIN
                DELETE FROM __SCHEMA__.email_dns_operations o WHERE (o.tenant_id, o.id) IN (
                    SELECT x.tenant_id, x.id FROM __SCHEMA__.email_dns_operations x
                    WHERE x.completed_at < clock_timestamp() - interval '90 days' LIMIT 100 FOR UPDATE SKIP LOCKED);
                DELETE FROM __SCHEMA__.email_dns_plans p WHERE (p.tenant_id, p.id) IN (
                    SELECT x.tenant_id, x.id FROM __SCHEMA__.email_dns_plans x
                    WHERE x.created_at < clock_timestamp() - interval '1 day' AND NOT EXISTS (
                        SELECT 1 FROM __SCHEMA__.email_dns_operations o WHERE o.tenant_id = x.tenant_id AND o.plan_id = x.id)
                    LIMIT 100 FOR UPDATE SKIP LOCKED);
                SELECT o.* INTO picked FROM __SCHEMA__.email_dns_operations o
                WHERE o.state = 'pending' OR (o.state = 'applying' AND o.lease_until < clock_timestamp())
                ORDER BY o.created_at LIMIT 1 FOR UPDATE SKIP LOCKED;
                IF NOT FOUND THEN RETURN; END IF;
                UPDATE __SCHEMA__.email_dns_operations o SET state = 'applying', lease_id = lease,
                    lease_until = clock_timestamp() + interval '5 minutes'
                WHERE o.tenant_id = picked.tenant_id AND o.id = picked.id;
                RETURN QUERY
                SELECT picked.tenant_id, picked.id, lease, picked.state = 'applying', d.name,
                    t.active AND d.enabled AND NOT d.retired,
                    d.claimed AND COALESCE(d.verified_until > clock_timestamp(), false),
                    c.provider, c.credential_kind, c.id, c.zone_resource, c.zone_name, c.record_types, c.directory_id,
                    c.application_id, c.secret_key_id, c.secret_envelope, c.status,
                    EXISTS (SELECT 1 FROM __SCHEMA__.email_dns_zone_grants g WHERE g.tenant_id = picked.tenant_id
                        AND lower(g.zone_resource) = lower(c.zone_resource) AND g.revoked_at IS NULL),
                    (SELECT COALESCE(jsonb_agg(e.value ORDER BY e.ordinality), '[]'::jsonb)
                        FROM jsonb_array_elements(p.changes) WITH ORDINALITY e
                        WHERE (e.value->>'id')::uuid = ANY (picked.change_ids))
                FROM __SCHEMA__.email_dns_plans p
                JOIN __SCHEMA__.email_dns_connections c ON c.tenant_id = p.tenant_id AND c.id = picked.connection_id
                JOIN __SCHEMA__.email_domains d ON d.tenant_id = p.tenant_id AND d.id = picked.domain_id
                JOIN __SCHEMA__.tenants t ON t.id = p.tenant_id
                WHERE p.tenant_id = picked.tenant_id AND p.id = picked.plan_id;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_dns_provision_claim() FROM PUBLIC;

        -- Only the holder of the current lease reports. Confirmed values become, or stop being, owned.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_dns_provision_complete(uuid, uuid, uuid, text, jsonb)
            RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE done __SCHEMA__.email_dns_operations%ROWTYPE; resource text;
            BEGIN
                IF $4 IS NULL OR $4 NOT IN ('applied', 'partially_applied', 'conflict', 'failed', 'uncertain', 'cancelled')
                    OR $5 IS NULL OR jsonb_typeof($5) <> 'array' THEN RETURN false; END IF;
                UPDATE __SCHEMA__.email_dns_operations o SET state = $4, results = $5, completed_at = clock_timestamp(),
                    lease_id = NULL, lease_until = NULL
                WHERE o.tenant_id = $1 AND o.id = $2 AND o.lease_id = $3 AND o.state = 'applying'
                    AND o.lease_until > clock_timestamp()
                RETURNING o.* INTO done;
                IF NOT FOUND THEN RETURN false; END IF;
                SELECT c.zone_resource INTO resource FROM __SCHEMA__.email_dns_connections c
                WHERE c.tenant_id = $1 AND c.id = done.connection_id;
                DELETE FROM __SCHEMA__.email_dns_owned_values v
                USING jsonb_array_elements($5) r, jsonb_array_elements_text(r.value->'removed') x
                WHERE r.value->>'state' = 'Applied' AND v.tenant_id = $1 AND lower(v.zone_resource) = lower(resource)
                    AND v.name = r.value->>'name' AND v.type = r.value->>'type' AND v.value = x.value;
                INSERT INTO __SCHEMA__.email_dns_owned_values (tenant_id, domain_id, zone_resource, name, type, value, operation_id)
                SELECT $1, done.domain_id, resource, r.value->>'name', r.value->>'type', x.value, $2
                FROM jsonb_array_elements($5) r, jsonb_array_elements_text(r.value->'added') x
                WHERE r.value->>'state' = 'Applied'
                ON CONFLICT (tenant_id, lower(zone_resource), name, type, md5(value)) DO NOTHING;
                INSERT INTO __SCHEMA__.email_dns_audit (tenant_id, subject_id, action) VALUES ($1, $2, 'operation.completed');
                RETURN true;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_dns_provision_complete(uuid, uuid, uuid, text, jsonb) FROM PUBLIC;
        """;
}
