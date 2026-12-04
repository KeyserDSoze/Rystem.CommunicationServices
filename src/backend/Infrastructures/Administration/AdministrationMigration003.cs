namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration003
{
    internal const string Sql = """
        CREATE TABLE organization_audit (
            id uuid PRIMARY KEY,
            tenant_id uuid NOT NULL REFERENCES tenants(id),
            actor_tenant_id uuid NOT NULL,
            actor_administrator_id uuid NOT NULL,
            action text NOT NULL CHECK (action = 'organization.created'),
            occurred_at timestamptz NOT NULL DEFAULT now(),
            FOREIGN KEY (actor_tenant_id, actor_administrator_id) REFERENCES administrators(tenant_id, id)
        );
        CREATE INDEX organization_audit_tenant ON organization_audit(tenant_id, occurred_at);
        """;
}
