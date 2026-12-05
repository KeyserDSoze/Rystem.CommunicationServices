namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration011
{
    internal const string Sql = """
        CREATE TABLE email_domain_query_windows (
            tenant_id uuid PRIMARY KEY REFERENCES tenants(id),
            started_at timestamptz NOT NULL,
            attempts integer NOT NULL CHECK (attempts BETWEEN 1 AND 10)
        );
        ALTER TABLE email_domain_query_windows ENABLE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON email_domain_query_windows
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        """;
}
