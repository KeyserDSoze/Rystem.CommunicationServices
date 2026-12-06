namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration014
{
    internal const string Sql = """
        CREATE TABLE email_dkim_keys (
            tenant_id uuid NOT NULL, domain_id uuid NOT NULL, id uuid NOT NULL,
            public_key text NOT NULL CHECK (length(public_key) BETWEEN 1 AND 1024),
            wrapping_key_id text NOT NULL CHECK (length(wrapping_key_id) BETWEEN 1 AND 64),
            envelope bytea NOT NULL CHECK (octet_length(envelope) BETWEEN 30 AND 4096),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (tenant_id, domain_id, id),
            UNIQUE (id),
            FOREIGN KEY (tenant_id, domain_id) REFERENCES email_domains(tenant_id, id)
        );
        CREATE TABLE email_dkim_audit (
            id uuid PRIMARY KEY, tenant_id uuid NOT NULL, domain_id uuid NOT NULL, key_id uuid NOT NULL,
            actor_administrator_id uuid NOT NULL, action text NOT NULL CHECK (action = 'dkim.created'),
            occurred_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (tenant_id, domain_id, key_id) REFERENCES email_dkim_keys(tenant_id, domain_id, id),
            FOREIGN KEY (tenant_id, actor_administrator_id) REFERENCES administrators(tenant_id, id)
        );
        CREATE INDEX email_dkim_audit_tenant ON email_dkim_audit(tenant_id, occurred_at);
        CREATE TABLE email_dkim_creation_windows (
            tenant_id uuid PRIMARY KEY REFERENCES tenants(id),
            started_at timestamptz NOT NULL,
            attempts integer NOT NULL CHECK (attempts BETWEEN 1 AND 3)
        );
        ALTER TABLE email_dkim_keys ENABLE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON email_dkim_keys
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        REVOKE ALL ON email_dkim_keys FROM PUBLIC;
        ALTER TABLE email_dkim_audit ENABLE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON email_dkim_audit
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        REVOKE ALL ON email_dkim_audit FROM PUBLIC;
        ALTER TABLE email_dkim_creation_windows ENABLE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON email_dkim_creation_windows
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        REVOKE ALL ON email_dkim_creation_windows FROM PUBLIC;
        """;
}
