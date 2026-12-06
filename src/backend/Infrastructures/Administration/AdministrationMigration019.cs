namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration019
{
    internal const string Sql = """
        CREATE TABLE email_senders (
            tenant_id uuid NOT NULL,
            id uuid NOT NULL CHECK (id <> '00000000-0000-0000-0000-000000000000'),
            domain_id uuid NOT NULL,
            address text COLLATE "C" NOT NULL CHECK (octet_length(address) BETWEEN 3 AND 254),
            enabled boolean NOT NULL DEFAULT true,
            version bigint NOT NULL DEFAULT 0 CHECK (version >= 0),
            PRIMARY KEY (tenant_id, id),
            UNIQUE (tenant_id, domain_id, address),
            FOREIGN KEY (tenant_id, domain_id) REFERENCES email_domains(tenant_id, id)
        );
        CREATE TABLE email_sender_audit (
            id uuid PRIMARY KEY,
            tenant_id uuid NOT NULL,
            sender_id uuid NOT NULL,
            actor_administrator_id uuid NOT NULL,
            action text NOT NULL CHECK (action IN ('sender.created','sender.enabled','sender.disabled')),
            occurred_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (tenant_id, sender_id) REFERENCES email_senders(tenant_id, id),
            FOREIGN KEY (tenant_id, actor_administrator_id) REFERENCES administrators(tenant_id, id)
        );
        CREATE INDEX email_sender_audit_tenant ON email_sender_audit(tenant_id, occurred_at);
        ALTER TABLE email_senders ENABLE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON email_senders
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        ALTER TABLE email_sender_audit ENABLE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON email_sender_audit
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        REVOKE ALL ON email_senders, email_sender_audit FROM PUBLIC;
        """;
}
