namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration023
{
    internal const string Sql = """
        CREATE TABLE __SCHEMA__.email_api_key_auth_budget (
            singleton boolean PRIMARY KEY CHECK (singleton),
            started_at timestamptz NOT NULL,
            attempts integer NOT NULL CHECK (attempts BETWEEN 0 AND 600)
        );
        INSERT INTO __SCHEMA__.email_api_key_auth_budget VALUES (true,clock_timestamp(),0);
        REVOKE ALL ON __SCHEMA__.email_api_key_auth_budget FROM PUBLIC;

        -- One bounded lookup per attempt, regardless of whether the public selector is known.
        CREATE FUNCTION __SCHEMA__.rystem_api_key_auth_lookup(uuid)
        RETURNS TABLE (status integer, tenant_id uuid, digest bytea, expires_at timestamptz)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
        AS $function$
        DECLARE started timestamptz; used integer; instant timestamptz;
        BEGIN
            SELECT b.started_at,b.attempts INTO started,used
                FROM __SCHEMA__.email_api_key_auth_budget b WHERE b.singleton FOR UPDATE;
            IF NOT FOUND THEN
                RETURN QUERY SELECT 2,NULL::uuid,NULL::bytea,NULL::timestamptz;
                RETURN;
            END IF;
            instant := clock_timestamp();
            IF started <= instant - interval '1 minute' THEN
                started := instant;
                used := 0;
            END IF;
            IF used >= 600 THEN
                RETURN QUERY SELECT 2,NULL::uuid,NULL::bytea,NULL::timestamptz;
                RETURN;
            END IF;
            UPDATE __SCHEMA__.email_api_key_auth_budget b SET started_at=started,attempts=used+1 WHERE b.singleton;
            RETURN QUERY
                SELECT 1,k.tenant_id,k.digest,k.expires_at
                FROM __SCHEMA__.email_api_keys k JOIN __SCHEMA__.tenants t ON t.id=k.tenant_id
                WHERE k.id=$1 AND t.active AND k.revoked_at IS NULL AND k.expires_at>clock_timestamp();
            IF NOT FOUND THEN RETURN QUERY SELECT 0,NULL::uuid,NULL::bytea,NULL::timestamptz; END IF;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_auth_lookup(uuid) FROM PUBLIC;

        -- Recheck after application-side digest comparison; never returns secret material.
        CREATE FUNCTION __SCHEMA__.rystem_api_key_auth_current(uuid,uuid)
        RETURNS boolean LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
        AS $function$
            SELECT EXISTS (SELECT 1
                FROM __SCHEMA__.email_api_keys k JOIN __SCHEMA__.tenants t ON t.id=k.tenant_id
                WHERE k.tenant_id=$1 AND k.id=$2 AND t.active AND k.revoked_at IS NULL
                    AND k.expires_at>clock_timestamp());
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_auth_current(uuid,uuid) FROM PUBLIC;
        """;
}
