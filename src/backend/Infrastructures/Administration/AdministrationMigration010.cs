namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration010
{
    internal const string Sql = """
        ALTER TABLE email_domains ADD COLUMN enabled boolean NOT NULL DEFAULT true;
        ALTER TABLE email_domains ADD COLUMN retired boolean NOT NULL DEFAULT false;
        ALTER TABLE email_domains ADD CONSTRAINT email_domains_retired_state
            CHECK (NOT retired OR (NOT enabled AND NOT claimed AND verified_until IS NULL));
        ALTER TABLE email_domains ADD CONSTRAINT email_domains_disabled_proof
            CHECK (enabled OR verified_until IS NULL);
        ALTER TABLE email_domains DROP CONSTRAINT email_domains_tenant_id_name_key;
        CREATE UNIQUE INDEX email_domains_current_name ON email_domains(tenant_id, name) WHERE NOT retired;
        ALTER TABLE email_domain_audit DROP CONSTRAINT email_domain_audit_action_check;
        ALTER TABLE email_domain_audit ADD CONSTRAINT email_domain_audit_action_check
            CHECK (action IN ('domain.registered', 'domain.verified', 'domain.proof_missing',
                'domain.disabled', 'domain.enabled', 'domain.released'));
        -- A retired identity is a tombstone; ordinary UPDATE cannot revive or modify it.
        CREATE POLICY current_domain_update ON email_domains AS RESTRICTIVE FOR UPDATE
            USING (NOT retired) WITH CHECK (true);
        """;
}
