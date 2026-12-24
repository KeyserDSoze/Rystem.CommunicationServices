namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration046
{
    internal const string Sql = """
        -- The facts behind "can this organization send?", without message data. It reads tables no runtime role
        -- may read, so it answers only for the current tenant scope and a current administrator. The conditions
        -- for a usable domain, DKIM key, sender and grant are those of the send fence and of DKIM signing.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_readiness(uuid, uuid, bigint)
            RETURNS TABLE (checked_at timestamptz, domain_registered boolean, domain_verified boolean, proof_lapsed boolean,
                proof_until timestamptz, dkim_ready boolean, dkim_until timestamptz, ready_sender uuid, ready_address text,
                granted_sender uuid, granted_address text, unfinished integer, oldest_unfinished timestamptz, bounce_hold boolean, payload_overdue boolean, recently_sent boolean)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE instant timestamptz := clock_timestamp();
            BEGIN
                IF $1 IS DISTINCT FROM NULLIF(current_setting('rystem.tenant_id', true), '')::uuid THEN RETURN; END IF;
                PERFORM 1 FROM __SCHEMA__.tenants t JOIN __SCHEMA__.administrators a ON a.tenant_id = t.id
                WHERE t.id = $1 AND t.active AND a.id = $2 AND a.version = $3 AND a.enabled AND NOT a.must_change_password;
                IF NOT FOUND THEN RETURN; END IF;
                RETURN QUERY
                WITH domains AS (
                    -- A registration is claimed only once verified, and a disabled domain sends nothing.
                    SELECT d.id, d.enabled, d.verified_until, d.dkim_proof_floor,
                        d.enabled AND d.claimed AND COALESCE(d.verified_until > instant, false) AS verified
                    FROM __SCHEMA__.email_domains d
                    WHERE d.tenant_id = $1 AND NOT d.retired
                ), signing AS (
                    SELECT d.id AS domain_id, k.publication_verified_until AS until
                    FROM domains d JOIN __SCHEMA__.email_dkim_keys k ON k.tenant_id = $1 AND k.domain_id = d.id
                    WHERE d.verified AND k.lifecycle_state = 'active' AND k.publication_domain_version >= d.dkim_proof_floor
                        AND k.publication_verified_until > instant
                ), senders AS (
                    SELECT s.id, s.address FROM __SCHEMA__.email_senders s
                    WHERE s.tenant_id = $1 AND s.enabled AND s.domain_id IN (SELECT g.domain_id FROM signing g)
                ), granted AS (
                    SELECT s.id, s.address FROM senders s WHERE EXISTS (
                        SELECT 1 FROM __SCHEMA__.email_api_keys k
                        JOIN __SCHEMA__.email_api_key_grants a ON a.tenant_id = k.tenant_id AND a.key_id = k.id
                        WHERE k.tenant_id = $1 AND k.revoked_at IS NULL AND k.expires_at > instant
                            AND (a.target_kind = 1 AND a.target_id = s.id
                                OR a.target_kind = 2 AND EXISTS (
                                    SELECT 1 FROM __SCHEMA__.email_sender_groups g
                                    JOIN __SCHEMA__.email_sender_group_members m ON m.tenant_id = g.tenant_id AND m.group_id = g.id
                                    WHERE g.tenant_id = $1 AND g.id = a.target_id AND g.enabled AND m.sender_id = s.id)))
                )
                SELECT instant,
                    EXISTS (SELECT 1 FROM domains),
                    EXISTS (SELECT 1 FROM domains d WHERE d.verified),
                    -- A refresh that no longer finds the record removes the proof; the audit remembers it.
                    EXISTS (SELECT 1 FROM domains d WHERE d.enabled AND NOT d.verified AND (d.verified_until IS NOT NULL OR EXISTS (
                        SELECT 1 FROM __SCHEMA__.email_domain_audit e WHERE e.tenant_id = $1 AND e.domain_id = d.id
                            AND e.action IN ('domain.verified', 'domain.refresh_verified')))),
                    (SELECT min(d.verified_until) FROM domains d WHERE d.verified),
                    EXISTS (SELECT 1 FROM signing),
                    (SELECT min(g.until) FROM signing g),
                    ready.id, ready.address, usable.id, usable.address,
                    -- The enqueue capacity; there is nothing more to learn beyond it.
                    (SELECT count(*)::integer FROM (SELECT 1 FROM __SCHEMA__.email_outbox e
                        WHERE e.tenant_id = $1 AND e.state IN ('pending', 'leased', 'handing_off') LIMIT 10000) queued),
                    (SELECT min(e.created_at) FROM __SCHEMA__.email_outbox e
                        WHERE e.tenant_id = $1 AND e.state IN ('pending', 'leased', 'handing_off')),
                    EXISTS (SELECT 1 FROM __SCHEMA__.email_bounce_holds h WHERE h.tenant_id = $1),
                    EXISTS (SELECT 1 FROM __SCHEMA__.email_outbox e WHERE e.tenant_id = $1
                        AND e.state IN ('sent', 'failed', 'uncertain') AND e.payload_purged_at IS NULL
                        AND e.completed_at < instant - interval '31 days'),
                    EXISTS (SELECT 1 FROM __SCHEMA__.email_outbox e WHERE e.tenant_id = $1 AND e.state = 'sent'
                        AND e.completed_at > instant - interval '7 days')
                FROM (SELECT 1) one
                LEFT JOIN LATERAL (SELECT s.id, s.address::text FROM senders s ORDER BY s.address, s.id LIMIT 1) ready ON true
                LEFT JOIN LATERAL (SELECT s.id, s.address::text FROM granted s ORDER BY s.address, s.id LIMIT 1) usable ON true;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_readiness(uuid, uuid, bigint) FROM PUBLIC;
        """;
}
