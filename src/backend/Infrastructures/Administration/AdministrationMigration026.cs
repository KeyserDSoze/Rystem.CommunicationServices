namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration026
{
    internal const string Sql = """
        CREATE TABLE __SCHEMA__.email_api_key_ingress_budget (
            bucket integer PRIMARY KEY CHECK (bucket BETWEEN 0 AND 4096),
            started_at timestamptz NOT NULL,
            attempts integer NOT NULL CHECK (attempts BETWEEN 0 AND 30)
        );
        REVOKE ALL ON __SCHEMA__.email_api_key_ingress_budget FROM PUBLIC;

        CREATE FUNCTION __SCHEMA__.rystem_api_key_ingress_reserve(integer)
        RETURNS boolean
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE started timestamptz; used integer; instant timestamptz;
        BEGIN
            IF $1 IS NULL OR $1 NOT BETWEEN 0 AND 4096 THEN RETURN false; END IF;
            INSERT INTO __SCHEMA__.email_api_key_ingress_budget(bucket,started_at,attempts)
                VALUES ($1,clock_timestamp(),0) ON CONFLICT DO NOTHING;
            SELECT b.started_at,b.attempts INTO started,used
                FROM __SCHEMA__.email_api_key_ingress_budget b WHERE b.bucket=$1 FOR UPDATE;
            IF NOT FOUND THEN RETURN false; END IF;
            instant := clock_timestamp();
            IF started <= instant - interval '1 minute' THEN
                started := instant;
                used := 0;
            END IF;
            IF used>=30 THEN RETURN false; END IF;
            UPDATE __SCHEMA__.email_api_key_ingress_budget
                SET started_at=started,attempts=used+1 WHERE bucket=$1;
            RETURN true;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_ingress_reserve(integer) FROM PUBLIC;
        """;
}
