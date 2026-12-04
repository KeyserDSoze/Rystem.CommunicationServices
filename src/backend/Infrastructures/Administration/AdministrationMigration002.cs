namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration002
{
    internal const string Sql = """
        CREATE TABLE admin_sessions (
            token_digest bytea PRIMARY KEY CHECK (octet_length(token_digest) = 32),
            tenant_id uuid NOT NULL,
            administrator_id uuid NOT NULL,
            credential_version bigint NOT NULL,
            expires_at timestamptz NOT NULL,
            FOREIGN KEY (tenant_id, administrator_id) REFERENCES administrators(tenant_id, id) ON DELETE CASCADE
        );
        CREATE INDEX admin_sessions_expiry ON admin_sessions(expires_at);
        CREATE TABLE admin_attempt_windows (
            bucket text PRIMARY KEY,
            started_at timestamptz NOT NULL,
            attempts integer NOT NULL CHECK (attempts BETWEEN 1 AND 5)
        );
        """;
}
