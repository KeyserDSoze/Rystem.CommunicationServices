namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration020
{
    internal const string Sql = """
        CREATE TABLE email_sender_groups (
            tenant_id uuid NOT NULL REFERENCES tenants(id),
            id uuid NOT NULL CHECK (id <> '00000000-0000-0000-0000-000000000000'),
            name text COLLATE "C" NOT NULL CHECK (length(name) BETWEEN 1 AND 80),
            enabled boolean NOT NULL DEFAULT true,
            version bigint NOT NULL DEFAULT 0 CHECK (version >= 0),
            PRIMARY KEY (tenant_id,id),
            UNIQUE (tenant_id,name)
        );
        CREATE TABLE email_sender_group_members (
            tenant_id uuid NOT NULL,
            group_id uuid NOT NULL,
            sender_id uuid NOT NULL,
            PRIMARY KEY (tenant_id,group_id,sender_id),
            FOREIGN KEY (tenant_id,group_id) REFERENCES email_sender_groups(tenant_id,id),
            FOREIGN KEY (tenant_id,sender_id) REFERENCES email_senders(tenant_id,id)
        );
        CREATE TABLE email_sender_group_audit (
            id uuid PRIMARY KEY,
            tenant_id uuid NOT NULL,
            group_id uuid NOT NULL,
            sender_id uuid,
            actor_administrator_id uuid NOT NULL,
            action text NOT NULL,
            occurred_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            CHECK ((sender_id IS NULL AND action IN ('group.created','group.enabled','group.disabled'))
                OR (sender_id IS NOT NULL AND action IN ('group.member_added','group.member_removed'))),
            FOREIGN KEY (tenant_id,group_id) REFERENCES email_sender_groups(tenant_id,id),
            FOREIGN KEY (tenant_id,sender_id) REFERENCES email_senders(tenant_id,id),
            FOREIGN KEY (tenant_id,actor_administrator_id) REFERENCES administrators(tenant_id,id)
        );
        CREATE INDEX email_sender_group_audit_tenant ON email_sender_group_audit(tenant_id,occurred_at);
        ALTER TABLE email_sender_groups ENABLE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON email_sender_groups
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        ALTER TABLE email_sender_group_members ENABLE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON email_sender_group_members
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        ALTER TABLE email_sender_group_audit ENABLE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON email_sender_group_audit
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        REVOKE ALL ON email_sender_groups,email_sender_group_members,email_sender_group_audit FROM PUBLIC;
        """;
}
