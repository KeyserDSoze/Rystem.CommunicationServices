namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration050
{
    internal const string Sql = """
        -- An organization's authorization of one DNS zone at one provider, with its consent and audit (005).
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_dns_connections (
            tenant_id uuid NOT NULL REFERENCES __SCHEMA__.tenants(id),
            id uuid NOT NULL,
            provider smallint NOT NULL CHECK (provider = 1),
            credential_kind smallint NOT NULL CHECK (credential_kind IN (1, 2)),
            zone_resource text NOT NULL CHECK (length(zone_resource) BETWEEN 1 AND 500),
            zone_name text NOT NULL CHECK (length(zone_name) BETWEEN 3 AND 253 AND zone_name = lower(zone_name)),
            record_types text[] NOT NULL CHECK (cardinality(record_types) BETWEEN 1 AND 2 AND record_types <@ ARRAY['TXT','MX']),
            directory_id uuid,
            application_id uuid,
            secret_key_id text CHECK (length(secret_key_id) BETWEEN 1 AND 64),
            secret_envelope bytea CHECK (octet_length(secret_envelope) BETWEEN 1 AND 4096),
            status text NOT NULL CHECK (status IN ('active', 'check_failed', 'revoked')),
            last_check text CHECK (last_check IN ('success', 'unauthorized', 'zone_not_found', 'conflict', 'rate_limited',
                'unavailable', 'uncertain')),
            checked_at timestamptz,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            revoked_at timestamptz,
            PRIMARY KEY (tenant_id, id),
            CONSTRAINT dns_connection_revoked CHECK ((status = 'revoked') = (revoked_at IS NOT NULL)),
            -- A managed identity has no secret; a service principal loses it on revocation and never before.
            CONSTRAINT dns_connection_secret CHECK (
                (secret_envelope IS NULL) = (secret_key_id IS NULL)
                AND ((credential_kind = 1 AND directory_id IS NULL AND application_id IS NULL AND secret_envelope IS NULL)
                    OR (credential_kind = 2 AND directory_id IS NOT NULL AND application_id IS NOT NULL
                        AND (secret_envelope IS NULL) = (status = 'revoked'))))
        );
        CREATE UNIQUE INDEX IF NOT EXISTS email_dns_connections_zone
            ON __SCHEMA__.email_dns_connections(tenant_id, zone_name) WHERE status <> 'revoked';

        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_dns_consents (
            tenant_id uuid NOT NULL,
            id uuid NOT NULL DEFAULT gen_random_uuid(),
            connection_id uuid NOT NULL,
            actor_administrator_id uuid NOT NULL,
            consent_version text NOT NULL CHECK (consent_version ~ '^[a-z0-9-]{1,64}$'),
            provider smallint NOT NULL,
            zone_resource text NOT NULL,
            record_types text[] NOT NULL,
            accepted_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (tenant_id, id),
            FOREIGN KEY (tenant_id, connection_id) REFERENCES __SCHEMA__.email_dns_connections(tenant_id, id)
        );

        -- actor_tenant_id differs from tenant_id when the platform administrator acts on an organization.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_dns_audit (
            tenant_id uuid NOT NULL REFERENCES __SCHEMA__.tenants(id),
            id uuid NOT NULL DEFAULT gen_random_uuid(),
            subject_id uuid NOT NULL,
            actor_tenant_id uuid,
            actor_administrator_id uuid,
            action text NOT NULL CHECK (action IN ('connection.created', 'connection.checked',
                'connection.credential_replaced', 'connection.revoked', 'zone_grant.created', 'zone_grant.revoked',
                'plan.applied', 'operation.completed')),
            occurred_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (tenant_id, id)
        );

        -- Calls to a provider made for an organization in the current minute (005-FR-029).
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_dns_provider_budget (
            tenant_id uuid PRIMARY KEY REFERENCES __SCHEMA__.tenants(id),
            started_at timestamptz NOT NULL,
            calls integer NOT NULL CHECK (calls >= 0)
        );

        ALTER TABLE __SCHEMA__.email_dns_connections ENABLE ROW LEVEL SECURITY;
        ALTER TABLE __SCHEMA__.email_dns_consents ENABLE ROW LEVEL SECURITY;
        ALTER TABLE __SCHEMA__.email_dns_audit ENABLE ROW LEVEL SECURITY;
        ALTER TABLE __SCHEMA__.email_dns_provider_budget ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.email_dns_connections;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_dns_connections
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.email_dns_consents;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_dns_consents
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.email_dns_audit;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_dns_audit
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.email_dns_provider_budget;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_dns_provider_budget
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        REVOKE ALL ON __SCHEMA__.email_dns_connections, __SCHEMA__.email_dns_consents, __SCHEMA__.email_dns_audit,
            __SCHEMA__.email_dns_provider_budget FROM PUBLIC;
        """;
}
