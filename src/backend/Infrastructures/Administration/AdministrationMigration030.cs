namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration030
{
    internal const string Sql = """
        CREATE FUNCTION __SCHEMA__.rystem_api_key_outbox_status(uuid,uuid,uuid)
        RETURNS TABLE (message_id uuid,state text,attempt_count integer,created_at timestamptz,
            completed_at timestamptz,failure_code text)
        LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
            SELECT e.id,e.state,e.attempt_count,e.created_at,e.completed_at,e.failure_code
            FROM __SCHEMA__.email_outbox e
            JOIN __SCHEMA__.email_api_keys k ON k.tenant_id=e.tenant_id AND k.id=e.key_id
            JOIN __SCHEMA__.tenants t ON t.id=e.tenant_id
            WHERE e.tenant_id=$1 AND e.key_id=$2 AND e.id=$3 AND t.active
                AND k.revoked_at IS NULL AND k.expires_at>clock_timestamp();
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_outbox_status(uuid,uuid,uuid) FROM PUBLIC;
        """;
}
