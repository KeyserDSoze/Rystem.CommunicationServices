namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration017
{
    internal const string Sql = """
        CREATE FUNCTION __SCHEMA__.rystem_dkim_signing_snapshot(uuid,uuid)
        RETURNS TABLE (key_id uuid, domain_name text, public_key text, wrapping_key_id text,
            envelope bytea, domain_version bigint, publication_version bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        BEGIN
            PERFORM t.id FROM __SCHEMA__.tenants t WHERE t.id=$1 AND t.active FOR SHARE;
            IF NOT FOUND THEN RETURN; END IF;
            RETURN QUERY
                SELECT k.id,d.name,k.public_key,k.wrapping_key_id,k.envelope,d.verification_version,k.publication_version
                FROM __SCHEMA__.email_domains d
                JOIN __SCHEMA__.email_dkim_keys k ON k.tenant_id=d.tenant_id AND k.domain_id=d.id
                WHERE d.tenant_id=$1 AND d.id=$2 AND d.claimed AND d.enabled AND NOT d.retired
                    AND d.verified_until>clock_timestamp() AND k.lifecycle_state='active'
                    AND k.publication_domain_version=d.verification_version
                    AND k.publication_verified_until>clock_timestamp();
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_dkim_signing_snapshot(uuid,uuid) FROM PUBLIC;

        CREATE FUNCTION __SCHEMA__.rystem_dkim_signing_current(uuid,uuid,uuid,bigint,bigint)
        RETURNS boolean
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        BEGIN
            PERFORM t.id FROM __SCHEMA__.tenants t WHERE t.id=$1 AND t.active FOR SHARE;
            IF NOT FOUND THEN RETURN false; END IF;
            RETURN EXISTS (
                SELECT 1 FROM __SCHEMA__.email_domains d
                JOIN __SCHEMA__.email_dkim_keys k ON k.tenant_id=d.tenant_id AND k.domain_id=d.id
                WHERE d.tenant_id=$1 AND d.id=$2 AND k.id=$3 AND d.verification_version=$4
                    AND k.publication_version=$5 AND d.claimed AND d.enabled AND NOT d.retired
                    AND d.verified_until>clock_timestamp() AND k.lifecycle_state='active'
                    AND k.publication_domain_version=d.verification_version
                    AND k.publication_verified_until>clock_timestamp());
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_dkim_signing_current(uuid,uuid,uuid,bigint,bigint) FROM PUBLIC;
        """;
}
