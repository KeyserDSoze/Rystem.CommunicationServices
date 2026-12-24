namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration049
{
    internal const string Sql = """
        -- The SPF include of an organization's own relay, per domain, with the relay it was entered for (005).
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_dns_domain_settings (
            tenant_id uuid NOT NULL,
            domain_id uuid NOT NULL,
            relay_host text NOT NULL CHECK (length(relay_host) BETWEEN 1 AND 253),
            spf_include text CHECK (length(spf_include) BETWEEN 3 AND 253),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (tenant_id, domain_id),
            FOREIGN KEY (tenant_id, domain_id) REFERENCES __SCHEMA__.email_domains(tenant_id, id)
        );
        ALTER TABLE __SCHEMA__.email_dns_domain_settings ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.email_dns_domain_settings;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_dns_domain_settings
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        REVOKE ALL ON __SCHEMA__.email_dns_domain_settings FROM PUBLIC;

        ALTER TABLE __SCHEMA__.email_domain_audit DROP CONSTRAINT IF EXISTS email_domain_audit_action_check;
        ALTER TABLE __SCHEMA__.email_domain_audit ADD CONSTRAINT email_domain_audit_action_check CHECK (
            (actor_administrator_id IS NOT NULL AND action IN ('domain.registered','domain.verified','domain.proof_missing','domain.disabled','domain.enabled','domain.released','domain.dns_settings_saved'))
            OR (actor_administrator_id IS NULL AND action IN ('domain.refresh_verified','domain.refresh_missing','domain.refresh_unavailable')));
        """;
}
