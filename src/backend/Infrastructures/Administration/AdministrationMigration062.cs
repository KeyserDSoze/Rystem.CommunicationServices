namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration062
{
    internal const string Sql = """
        -- What the bounce listener of direct delivery may do (002-US-04, 004-FR-033): ask whether a return-path name
        -- is ours, and record what a report says about the one delivery whose token it carries. No table access.

        -- host: label.domain, lower case. The domain is the bounce host, which the preflight check probes, or a
        -- claimed sender domain.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_feedback_accepts(text) RETURNS boolean
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT EXISTS (
                SELECT 1 FROM __SCHEMA__.email_direct_settings s
                CROSS JOIN LATERAL (SELECT substr($1, length(s.return_path_label) + 2) AS domain) rest
                WHERE length($1) <= 253 AND starts_with($1, s.return_path_label || '.')
                    AND (rest.domain = s.bounce_host OR EXISTS (SELECT 1 FROM __SCHEMA__.email_domains d
                        WHERE d.name = rest.domain AND d.claimed)))
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_feedback_accepts(text) FROM PUBLIC;

        -- token, host, lower-case recipient, whether the report names only one recipient, outcome
        -- (1 delayed, 2 bounced, 3 bounced, no such mailbox).
        -- 0 nothing matches, 1 recorded, 2 already known, 3 the delivery has not finished: ask again later.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_feedback_record(uuid, text, text, boolean, integer)
            RETURNS integer LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE unit record; item __SCHEMA__.email_outbox%ROWTYPE; position integer; previous integer; handed integer;
                outcome integer := $5;
            BEGIN
                IF $1 IS NULL OR $2 IS NULL OR $3 IS NULL OR $4 IS NULL OR $5 IS NULL OR $5 NOT IN (1, 2, 3)
                    OR octet_length($3) NOT BETWEEN 3 AND 254 OR length($2) > 253 THEN RETURN 0; END IF;
                SELECT d.tenant_id AS tenant, d.message_id AS message, d.id AS unit INTO unit
                    FROM __SCHEMA__.email_outbox_deliveries d WHERE d.return_path_token = $1;
                IF NOT FOUND THEN RETURN 0; END IF;
                -- The organization first, as every writer of its rows does. Feedback stays valid after the key is
                -- revoked or the organization suspended.
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = unit.tenant FOR UPDATE;
                SELECT e.* INTO item FROM __SCHEMA__.email_outbox e
                    WHERE e.tenant_id = unit.tenant AND e.id = unit.message FOR UPDATE;
                -- The same 30 days as the private report channel, and only the name the message left from. Only direct
                -- deliveries: relays report through the attested private channel, and their token travels as ENVID.
                IF NOT FOUND OR item.payload_purged_at IS NOT NULL OR item.recipients IS NULL
                    OR NOT right($2, length(item.domain_name) + 1) = '.' || item.domain_name THEN RETURN 0; END IF;
                IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_outbox_deliveries d WHERE d.tenant_id = unit.tenant
                        AND d.message_id = unit.message AND d.id = unit.unit AND d.return_path_token = $1 AND d.kind = 3
                        AND COALESCE(item.completed_at, d.completed_at, clock_timestamp())
                            > clock_timestamp() - interval '720 hours') THEN RETURN 0; END IF;
                -- A report may overtake the end of the session that sent the message.
                IF EXISTS (SELECT 1 FROM __SCHEMA__.email_outbox_deliveries d WHERE d.tenant_id = unit.tenant
                        AND d.message_id = unit.message AND d.id = unit.unit AND d.state = 'handing_off')
                    THEN RETURN 3; END IF;
                SELECT count(*), min(r.ordinal) FILTER (WHERE lower(item.recipients[r.ordinal] COLLATE "C") = $3 COLLATE "C")
                    INTO handed, position FROM __SCHEMA__.email_outbox_recipients r
                    WHERE r.tenant_id = unit.tenant AND r.message_id = unit.message AND r.delivery_id = unit.unit
                        AND r.state IN ('accepted', 'uncertain');
                -- A forwarded address: the token already names the one recipient. A mailbox missing behind it says
                -- nothing final about the address written to, so it is not suppressed.
                IF position IS NULL AND $4 AND handed = 1 THEN
                    SELECT r.ordinal INTO position FROM __SCHEMA__.email_outbox_recipients r
                        WHERE r.tenant_id = unit.tenant AND r.message_id = unit.message AND r.delivery_id = unit.unit
                            AND r.state IN ('accepted', 'uncertain');
                    outcome := least(outcome, 2);
                END IF;
                IF position IS NULL THEN RETURN 0; END IF;
                -- Kind 1 is delayed, 2 bounced; a bounce is never taken back.
                SELECT b.kind INTO previous FROM __SCHEMA__.email_recipient_bounces b
                    WHERE b.tenant_id = unit.tenant AND b.message_id = unit.message AND b.recipient_index = position;
                IF previous IS NULL OR previous < least(outcome, 2) THEN
                    INSERT INTO __SCHEMA__.email_recipient_bounces(tenant_id, message_id, recipient_index, kind)
                        VALUES (unit.tenant, unit.message, position, least(outcome, 2))
                        ON CONFLICT (tenant_id, message_id, recipient_index)
                        DO UPDATE SET kind = EXCLUDED.kind, recorded_at = clock_timestamp();
                END IF;
                IF outcome = 3 THEN
                    IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_recipient_suppressions s WHERE s.tenant_id = unit.tenant
                            AND s.address = lower(item.recipients[position] COLLATE "C") AND NOT s.release_allowed)
                        THEN
                        PERFORM __SCHEMA__.rystem_suppression_record(unit.tenant,
                            lower(item.recipients[position] COLLATE "C"), unit.message);
                        RETURN 1;
                    END IF;
                END IF;
                RETURN CASE WHEN previous IS NULL OR previous < least(outcome, 2) THEN 1 ELSE 2 END;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_feedback_record(uuid, text, text, boolean, integer) FROM PUBLIC;
        """;
}
