namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration070
{
    internal const string Sql = """
        -- Several delivery hosts that are added and removed at any time (007): how much mail waits, which of them takes
        -- direct mail and no checks left behind by hosts that are gone.

        -- kinds. Units that are due now: a count only, for an autoscaler.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_backlog(integer[]) RETURNS bigint
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
            SELECT count(*) FROM __SCHEMA__.email_outbox_deliveries d
            WHERE d.state = 'pending' AND d.kind = ANY($1) AND d.next_attempt_at <= clock_timestamp()
                AND d.expires_at > clock_timestamp()
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_delivery_backlog(integer[]) FROM PUBLIC;

        -- host, its local addresses. Whether it takes direct mail: it can send it now, or no host that is alive can
        -- and the unit has to record why it waits.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_direct_ready(text, text[]) RETURNS boolean
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
            SELECT EXISTS (SELECT 1 FROM __SCHEMA__.email_direct_addresses a
                    WHERE a.local_address = ANY($2) AND __SCHEMA__.rystem_direct_address_usable(a.id, $1))
                OR NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_delivery_nodes n
                    JOIN __SCHEMA__.email_direct_addresses a ON a.local_address = ANY(n.local_addresses)
                    WHERE n.name <> $1 AND 3 = ANY(n.kinds) AND n.seen_at > clock_timestamp() - interval '2 minutes'
                        AND __SCHEMA__.rystem_direct_address_usable(a.id, n.name))
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_delivery_direct_ready(text, text[]) FROM PUBLIC;

        -- As at schema 61, and the checks of a host that has been gone for a week go too: replicas have new names.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_heartbeat(text, text[], integer[]) RETURNS void
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
            INSERT INTO __SCHEMA__.email_delivery_nodes(name, local_addresses, kinds) VALUES ($1, $2, $3)
                ON CONFLICT (name) DO UPDATE SET local_addresses = $2, kinds = $3, seen_at = clock_timestamp();
            DELETE FROM __SCHEMA__.email_delivery_nodes n WHERE n.seen_at < clock_timestamp() - interval '7 days';
            DELETE FROM __SCHEMA__.email_delivery_preflights p
                WHERE COALESCE(p.checked_at, p.claimed_at) < clock_timestamp() - interval '7 days'
                    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_delivery_nodes n WHERE n.name = p.node);
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_delivery_heartbeat(text, text[], integer[]) FROM PUBLIC;
        """;
}
