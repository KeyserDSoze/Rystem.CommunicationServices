namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration015
{
    internal const string Sql = """
        ALTER TABLE email_dkim_keys ADD COLUMN publication_version bigint NOT NULL DEFAULT 0 CHECK (publication_version >= 0);
        ALTER TABLE email_dkim_keys ADD COLUMN publication_verified_until timestamptz;
        ALTER TABLE email_dkim_keys ADD COLUMN publication_domain_version bigint;
        ALTER TABLE email_dkim_keys ADD CONSTRAINT dkim_publication_pair CHECK (
            (publication_verified_until IS NULL AND publication_domain_version IS NULL) OR
            (publication_verified_until IS NOT NULL AND publication_domain_version IS NOT NULL AND publication_domain_version >= 0));
        ALTER TABLE email_dkim_audit DROP CONSTRAINT email_dkim_audit_action_check;
        ALTER TABLE email_dkim_audit ADD CONSTRAINT email_dkim_audit_action_check CHECK (
            action IN ('dkim.created','dkim.publication_verified','dkim.publication_missing','dkim.publication_unavailable'));
        """;
}
