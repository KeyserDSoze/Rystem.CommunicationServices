namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration042
{
    internal const string Sql = """
        -- verification_version is the DNS concurrency token and moves on every refresh. The send fence compares
        -- authorization_version, which moves only when the domain's authorization really changes.
        ALTER TABLE __SCHEMA__.email_domains
            ADD COLUMN IF NOT EXISTS authorization_version bigint,
            ADD COLUMN IF NOT EXISTS dkim_proof_floor bigint;
        -- Messages queued before the upgrade captured verification_version.
        UPDATE __SCHEMA__.email_domains SET authorization_version=verification_version, dkim_proof_floor=verification_version
            WHERE authorization_version IS NULL;
        ALTER TABLE __SCHEMA__.email_domains
            ALTER COLUMN authorization_version SET DEFAULT 0,
            ALTER COLUMN authorization_version SET NOT NULL,
            ALTER COLUMN dkim_proof_floor SET DEFAULT 0,
            ALTER COLUMN dkim_proof_floor SET NOT NULL;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_domain_authorization_epoch() RETURNS trigger
        LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $function$
        BEGIN
            IF NEW.enabled IS DISTINCT FROM OLD.enabled OR NEW.retired IS DISTINCT FROM OLD.retired
                OR NEW.claimed IS DISTINCT FROM OLD.claimed
                -- Ownership lost, or proved again after it had lapsed. Renewing a live proof is not a change.
                OR (OLD.verified_until IS NOT NULL AND NEW.verified_until IS NULL)
                OR (NEW.verified_until IS NOT NULL AND NEW.verified_until IS DISTINCT FROM OLD.verified_until
                    AND (OLD.verified_until IS NULL OR OLD.verified_until<=clock_timestamp()))
            THEN
                NEW.authorization_version := OLD.authorization_version+1;
                -- DKIM publication proofs observed before this change no longer count.
                NEW.dkim_proof_floor := NEW.verification_version;
            END IF;
            RETURN NEW;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_domain_authorization_epoch() FROM PUBLIC;
        DROP TRIGGER IF EXISTS domain_authorization_epoch ON __SCHEMA__.email_domains;
        CREATE TRIGGER domain_authorization_epoch BEFORE UPDATE ON __SCHEMA__.email_domains
            FOR EACH ROW EXECUTE FUNCTION __SCHEMA__.rystem_domain_authorization_epoch();

        -- A tenant transition changes no domain column the trigger above watches, so it moves the epoch itself.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_dns_tenant_transition() RETURNS trigger
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        BEGIN
            UPDATE __SCHEMA__.email_domains d SET verification_version = d.verification_version + 1,
                authorization_version = d.authorization_version + 1, dkim_proof_floor = d.verification_version + 1,
                lease_id = NULL, lease_until = NULL, next_check_at = statement_timestamp()
            WHERE d.tenant_id = NEW.id AND NOT d.retired;
            RETURN NEW;
        END
        $function$;

        -- Same signatures and result columns, so existing grants are kept.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_send_snapshot(uuid,uuid,uuid)
        RETURNS TABLE (domain_id uuid, address text, domain_name text, tenant_version bigint,
            sender_version bigint, domain_version bigint, group_id uuid, group_version bigint)
        LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
            SELECT d.id,s.address,d.name,t.lifecycle_version,s.version,d.authorization_version,
                chosen.group_id,chosen.group_version
            FROM __SCHEMA__.email_api_keys k
            JOIN __SCHEMA__.tenants t ON t.id=k.tenant_id
            JOIN __SCHEMA__.email_senders s ON s.tenant_id=k.tenant_id AND s.id=$3
            JOIN __SCHEMA__.email_domains d ON d.tenant_id=s.tenant_id AND d.id=s.domain_id
            CROSS JOIN LATERAL (
                SELECT candidate.group_id,candidate.group_version FROM (
                    SELECT 1 AS priority,NULL::uuid AS group_id,NULL::bigint AS group_version
                    FROM __SCHEMA__.email_api_key_grants a
                    WHERE a.tenant_id=k.tenant_id AND a.key_id=k.id AND a.target_kind=1 AND a.target_id=s.id
                    UNION ALL
                    SELECT 2,g.id,g.version
                    FROM __SCHEMA__.email_api_key_grants a
                    JOIN __SCHEMA__.email_sender_groups g ON g.tenant_id=a.tenant_id AND g.id=a.target_id
                    JOIN __SCHEMA__.email_sender_group_members m ON m.tenant_id=g.tenant_id AND m.group_id=g.id
                    WHERE a.tenant_id=k.tenant_id AND a.key_id=k.id AND a.target_kind=2
                        AND g.enabled AND m.sender_id=s.id
                ) candidate ORDER BY candidate.priority,candidate.group_id LIMIT 1
            ) chosen
            WHERE k.tenant_id=$1 AND k.id=$2 AND t.active AND k.revoked_at IS NULL
                AND k.expires_at>clock_timestamp() AND s.enabled AND d.enabled AND d.claimed
                AND NOT d.retired AND d.verified_until>clock_timestamp();
        $function$;

        -- domain_version is now the authorization epoch. A publication proof stays usable across domain refreshes
        -- until it expires, is found missing, or the domain's authorization changes.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_dkim_signing_snapshot(uuid,uuid)
        RETURNS TABLE (key_id uuid, domain_name text, public_key text, wrapping_key_id text,
            envelope bytea, domain_version bigint, publication_version bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        BEGIN
            PERFORM t.id FROM __SCHEMA__.tenants t WHERE t.id=$1 AND t.active FOR SHARE;
            IF NOT FOUND THEN RETURN; END IF;
            RETURN QUERY
                SELECT k.id,d.name,k.public_key,k.wrapping_key_id,k.envelope,d.authorization_version,k.publication_version
                FROM __SCHEMA__.email_domains d
                JOIN __SCHEMA__.email_dkim_keys k ON k.tenant_id=d.tenant_id AND k.domain_id=d.id
                WHERE d.tenant_id=$1 AND d.id=$2 AND d.claimed AND d.enabled AND NOT d.retired
                    AND d.verified_until>clock_timestamp() AND k.lifecycle_state='active'
                    AND k.publication_domain_version>=d.dkim_proof_floor
                    AND k.publication_verified_until>clock_timestamp();
        END
        $function$;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_dkim_signing_current(uuid,uuid,uuid,bigint,bigint)
        RETURNS boolean
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        BEGIN
            PERFORM t.id FROM __SCHEMA__.tenants t WHERE t.id=$1 AND t.active FOR SHARE;
            IF NOT FOUND THEN RETURN false; END IF;
            RETURN EXISTS (
                SELECT 1 FROM __SCHEMA__.email_domains d
                JOIN __SCHEMA__.email_dkim_keys k ON k.tenant_id=d.tenant_id AND k.domain_id=d.id
                WHERE d.tenant_id=$1 AND d.id=$2 AND k.id=$3 AND d.authorization_version=$4
                    AND k.publication_version=$5 AND d.claimed AND d.enabled AND NOT d.retired
                    AND d.verified_until>clock_timestamp() AND k.lifecycle_state='active'
                    AND k.publication_domain_version>=d.dkim_proof_floor
                    AND k.publication_verified_until>clock_timestamp());
        END
        $function$;
        """;
}
