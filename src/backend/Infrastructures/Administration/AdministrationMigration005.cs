namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration005
{
    internal const string Sql = """
        ALTER TABLE tenants ENABLE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON tenants
            USING (id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);

        ALTER TABLE administrators ENABLE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON administrators
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        CREATE POLICY no_bootstrap_insert ON administrators AS RESTRICTIVE FOR INSERT
            WITH CHECK (NOT is_bootstrap);

        ALTER TABLE admin_sessions ENABLE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON admin_sessions
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);

        ALTER TABLE administrator_audit ENABLE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON administrator_audit
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);

        ALTER TABLE organization_audit ENABLE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON organization_audit
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        """;
}
