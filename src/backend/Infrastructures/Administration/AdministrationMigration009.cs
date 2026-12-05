namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration009
{
    internal const string Sql = """
        CREATE TABLE email_domains (
            tenant_id uuid NOT NULL REFERENCES tenants(id),
            id uuid NOT NULL,
            name text NOT NULL CHECK (length(name) BETWEEN 1 AND 232 AND name = lower(name)),
            txt_value text NOT NULL CHECK (length(txt_value) = 84),
            claimed boolean NOT NULL DEFAULT false,
            verified_until timestamptz,
            verification_version bigint NOT NULL DEFAULT 0 CHECK (verification_version >= 0),
            PRIMARY KEY (tenant_id, id),
            UNIQUE (tenant_id, name),
            CHECK (verified_until IS NULL OR claimed)
        );
        CREATE UNIQUE INDEX email_domains_claimed_name ON email_domains(name) WHERE claimed;

        CREATE TABLE email_domain_audit (
            id uuid PRIMARY KEY,
            tenant_id uuid NOT NULL,
            domain_id uuid NOT NULL,
            actor_administrator_id uuid NOT NULL,
            action text NOT NULL CHECK (action IN ('domain.registered', 'domain.verified', 'domain.proof_missing')),
            occurred_at timestamptz NOT NULL DEFAULT now(),
            FOREIGN KEY (tenant_id, domain_id) REFERENCES email_domains(tenant_id, id),
            FOREIGN KEY (tenant_id, actor_administrator_id) REFERENCES administrators(tenant_id, id)
        );
        CREATE INDEX email_domain_audit_tenant ON email_domain_audit(tenant_id, occurred_at);
        ALTER TABLE email_domains ENABLE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON email_domains
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        ALTER TABLE email_domain_audit ENABLE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON email_domain_audit
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        """;
}
