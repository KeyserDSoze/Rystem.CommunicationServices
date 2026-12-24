namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration055
{
    internal const string Sql = """
        -- Cloudflare (2), Route 53 (3) and Google Cloud DNS (4), each with its own kind of credential: API token (3),
        -- access key (4) and service account key (5). Azure (1) keeps managed identity (1) and service principal (2).
        ALTER TABLE __SCHEMA__.email_dns_connections DROP CONSTRAINT IF EXISTS email_dns_connections_provider_check;
        ALTER TABLE __SCHEMA__.email_dns_connections DROP CONSTRAINT IF EXISTS email_dns_connections_credential_kind_check;
        ALTER TABLE __SCHEMA__.email_dns_connections DROP CONSTRAINT IF EXISTS dns_connection_provider_credential;
        ALTER TABLE __SCHEMA__.email_dns_connections ADD CONSTRAINT dns_connection_provider_credential CHECK (
            (provider = 1 AND credential_kind IN (1, 2)) OR (provider = 2 AND credential_kind = 3)
            OR (provider = 3 AND credential_kind = 4) OR (provider = 4 AND credential_kind = 5));
        -- Only a managed identity has no secret; every other credential loses it on revocation and never before.
        ALTER TABLE __SCHEMA__.email_dns_connections DROP CONSTRAINT IF EXISTS dns_connection_secret;
        ALTER TABLE __SCHEMA__.email_dns_connections ADD CONSTRAINT dns_connection_secret CHECK (
            (secret_envelope IS NULL) = (secret_key_id IS NULL)
            AND (credential_kind = 2) = (directory_id IS NOT NULL)
            AND (directory_id IS NULL) = (application_id IS NULL)
            AND CASE WHEN credential_kind = 1 THEN secret_envelope IS NULL
                ELSE (secret_envelope IS NULL) = (status = 'revoked') END);
        """;
}
