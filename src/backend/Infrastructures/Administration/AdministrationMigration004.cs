namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration004
{
    internal const string Sql = """
        ALTER TABLE administrators ADD COLUMN enabled boolean NOT NULL DEFAULT true;
        ALTER TABLE administrators ADD CONSTRAINT administrators_bootstrap_enabled CHECK (NOT is_bootstrap OR enabled);
        CREATE TABLE administrator_audit (
            id uuid PRIMARY KEY,
            tenant_id uuid NOT NULL REFERENCES tenants(id),
            actor_administrator_id uuid NOT NULL,
            target_administrator_id uuid NOT NULL,
            action text NOT NULL CHECK (action IN ('administrator.created', 'administrator.disabled', 'administrator.enabled')),
            occurred_at timestamptz NOT NULL DEFAULT now(),
            FOREIGN KEY (tenant_id, actor_administrator_id) REFERENCES administrators(tenant_id, id),
            FOREIGN KEY (tenant_id, target_administrator_id) REFERENCES administrators(tenant_id, id)
        );
        CREATE INDEX administrator_audit_tenant ON administrator_audit(tenant_id, occurred_at);
        """;
}
