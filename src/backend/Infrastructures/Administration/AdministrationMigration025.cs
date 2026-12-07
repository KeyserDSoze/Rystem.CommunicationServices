namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration025
{
    internal const string Sql = """
        CREATE TABLE __SCHEMA__.email_send_tenant_budget (
            tenant_id uuid PRIMARY KEY REFERENCES __SCHEMA__.tenants(id),
            started_at timestamptz NOT NULL,
            attempts integer NOT NULL CHECK (attempts BETWEEN 1 AND 200)
        );
        CREATE TABLE __SCHEMA__.email_send_key_budget (
            tenant_id uuid NOT NULL,
            key_id uuid NOT NULL,
            started_at timestamptz NOT NULL,
            attempts integer NOT NULL CHECK (attempts BETWEEN 1 AND 60),
            PRIMARY KEY (tenant_id,key_id),
            FOREIGN KEY (tenant_id,key_id) REFERENCES __SCHEMA__.email_api_keys(tenant_id,id)
        );
        REVOKE ALL ON __SCHEMA__.email_send_tenant_budget,__SCHEMA__.email_send_key_budget FROM PUBLIC;

        CREATE FUNCTION __SCHEMA__.rystem_api_key_send_reserve(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint)
        RETURNS integer
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE
            instant timestamptz;
            tenant_start timestamptz;
            key_start timestamptz;
            tenant_used integer;
            key_used integer;
        BEGIN
            -- All tenant administration, key lifecycle and quota mutations serialize on this row.
            PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id=$1 AND t.active FOR UPDATE;
            IF NOT FOUND THEN RETURN 0; END IF;
            IF NOT __SCHEMA__.rystem_api_key_send_current($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)
                THEN RETURN 0; END IF;

            instant := clock_timestamp();
            SELECT b.started_at,b.attempts INTO tenant_start,tenant_used
                FROM __SCHEMA__.email_send_tenant_budget b WHERE b.tenant_id=$1;
            IF NOT FOUND OR tenant_start <= instant - interval '1 minute' THEN
                tenant_start := instant;
                tenant_used := 0;
            END IF;
            SELECT b.started_at,b.attempts INTO key_start,key_used
                FROM __SCHEMA__.email_send_key_budget b WHERE b.tenant_id=$1 AND b.key_id=$2;
            IF NOT FOUND OR key_start <= instant - interval '1 minute' THEN
                key_start := instant;
                key_used := 0;
            END IF;
            IF tenant_used>=200 OR key_used>=60 THEN RETURN 2; END IF;
            -- Recheck time-dependent proof and key expiration immediately before charging both lanes.
            IF NOT __SCHEMA__.rystem_api_key_send_current($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)
                THEN RETURN 0; END IF;
            INSERT INTO __SCHEMA__.email_send_tenant_budget(tenant_id,started_at,attempts)
                VALUES ($1,tenant_start,tenant_used+1)
                ON CONFLICT (tenant_id) DO UPDATE SET started_at=EXCLUDED.started_at,attempts=EXCLUDED.attempts;
            INSERT INTO __SCHEMA__.email_send_key_budget(tenant_id,key_id,started_at,attempts)
                VALUES ($1,$2,key_start,key_used+1)
                ON CONFLICT (tenant_id,key_id) DO UPDATE SET started_at=EXCLUDED.started_at,attempts=EXCLUDED.attempts;
            RETURN 1;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_send_reserve(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint) FROM PUBLIC;
        """;
}
