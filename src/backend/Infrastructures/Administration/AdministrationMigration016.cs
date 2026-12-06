namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration016
{
    internal const string Sql = """
        ALTER TABLE email_dkim_keys ADD COLUMN lifecycle_state text NOT NULL DEFAULT 'pending'
            CHECK (lifecycle_state IN ('pending','active','retiring','revoked'));
        ALTER TABLE email_dkim_keys ADD CONSTRAINT dkim_inactive_publication CHECK (
            lifecycle_state NOT IN ('retiring','revoked') OR
            (publication_verified_until IS NULL AND publication_domain_version IS NULL));
        CREATE UNIQUE INDEX email_dkim_one_active ON email_dkim_keys(tenant_id,domain_id)
            WHERE lifecycle_state='active';
        ALTER TABLE email_dkim_audit DROP CONSTRAINT email_dkim_audit_action_check;
        ALTER TABLE email_dkim_audit ADD CONSTRAINT email_dkim_audit_action_check CHECK (
            action IN ('dkim.created','dkim.publication_verified','dkim.publication_missing','dkim.publication_unavailable',
                'dkim.activated','dkim.retiring','dkim.revoked'));
        CREATE FUNCTION dkim_guard_lifecycle() RETURNS trigger LANGUAGE plpgsql
            SET search_path = pg_catalog, pg_temp AS $function$
        BEGIN
            IF OLD.lifecycle_state IS DISTINCT FROM NEW.lifecycle_state THEN
                IF NOT (
                    (OLD.lifecycle_state='pending' AND NEW.lifecycle_state IN ('active','revoked')) OR
                    (OLD.lifecycle_state='active' AND NEW.lifecycle_state IN ('retiring','revoked')) OR
                    (OLD.lifecycle_state='retiring' AND NEW.lifecycle_state='revoked')
                ) OR NEW.publication_version <= OLD.publication_version THEN
                    RAISE EXCEPTION 'Invalid DKIM lifecycle transition' USING ERRCODE='23514';
                END IF;
            END IF;
            RETURN NEW;
        END
        $function$;
        REVOKE ALL ON FUNCTION dkim_guard_lifecycle() FROM PUBLIC;
        CREATE TRIGGER dkim_lifecycle_transition BEFORE UPDATE ON email_dkim_keys
            FOR EACH ROW EXECUTE FUNCTION dkim_guard_lifecycle();
        """;
}
