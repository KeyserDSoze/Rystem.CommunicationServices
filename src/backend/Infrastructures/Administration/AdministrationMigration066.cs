namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration066
{
    internal const string Sql = """
        -- Aligned envelope sender for relays (002-FR-039): the return path is b+token@label.domain, so reports come
        -- back to the platform's bounce listener. It needs the platform's bounce host.
        ALTER TABLE __SCHEMA__.email_outbox_deliveries
            ADD COLUMN IF NOT EXISTS return_path_aligned boolean NOT NULL DEFAULT false;

        -- tenant, message, unit, lease. The return-path label when the relay of this unit is in aligned mode now,
        -- and nothing otherwise. A unit once handed off aligned keeps accepting its reports.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_return_path(uuid, uuid, uuid, uuid) RETURNS text
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE unit_kind smallint; mode smallint; label text;
            BEGIN
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 FOR UPDATE;
                IF NOT FOUND THEN RETURN NULL; END IF;
                SELECT d.kind INTO unit_kind FROM __SCHEMA__.email_outbox_deliveries d
                    WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.id = $3 AND d.lease_id = $4 AND d.state = 'leased'
                        AND d.lease_until > clock_timestamp() FOR UPDATE;
                IF NOT FOUND THEN RETURN NULL; END IF;
                IF unit_kind = 1 THEN
                    SELECT r.return_path_mode INTO mode FROM __SCHEMA__.email_platform_relay r WHERE r.singleton;
                ELSIF unit_kind = 2 THEN
                    SELECT c.return_path_mode INTO mode FROM __SCHEMA__.email_transport_configurations c WHERE c.tenant_id = $1;
                END IF;
                IF mode IS DISTINCT FROM 2 THEN RETURN NULL; END IF;
                -- Without a bounce host nothing receives the reports: the sender address is used again.
                SELECT s.return_path_label INTO label FROM __SCHEMA__.email_direct_settings s WHERE s.bounce_host IS NOT NULL;
                IF label IS NULL THEN RETURN NULL; END IF;
                UPDATE __SCHEMA__.email_outbox_deliveries d SET return_path_aligned = true
                    WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.id = $3;
                RETURN label;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_delivery_return_path(uuid, uuid, uuid, uuid) FROM PUBLIC;

        -- Whether the organization's selected relay sends aligned, for the DNS records its domains need.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_transport_return_path(uuid, uuid, bigint)
            RETURNS TABLE (aligned boolean, return_path_label text, bounce_host text)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT COALESCE(CASE c.selected_kind
                    WHEN 1 THEN (SELECT r.return_path_mode = 2 FROM __SCHEMA__.email_platform_relay r WHERE r.singleton)
                    WHEN 2 THEN c.return_path_mode = 2 END, false),
                s.return_path_label, s.bounce_host
            FROM __SCHEMA__.email_direct_settings s
            LEFT JOIN __SCHEMA__.email_transport_configurations c ON c.tenant_id = $1
            WHERE __SCHEMA__.rystem_transport_admin($1, $2, $3)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_transport_return_path(uuid, uuid, bigint) FROM PUBLIC;

        -- As at schema 61, and the aligned mode when the platform can receive reports (status 9 otherwise).
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_transport_save(uuid, uuid, bigint, smallint, text, integer,
            smallint, text, bytea, text, smallint, integer, bigint) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE saved __SCHEMA__.email_transport_configurations%ROWTYPE;
            BEGIN
                IF NOT __SCHEMA__.rystem_transport_admin($1, $2, $3) THEN RETURN 1; END IF;
                IF $4 IS NULL OR $4 NOT IN (1, 2, 3) OR $11 IS NULL OR $11 NOT IN (1, 2) OR $12 IS NULL OR $12 NOT BETWEEN 1 AND 120
                    OR $13 IS NULL OR $13 < 0 THEN RETURN 5; END IF;
                PERFORM pg_advisory_xact_lock(hashtextextended('rystem.transport:' || $1::text, 0));
                SELECT c.* INTO saved FROM __SCHEMA__.email_transport_configurations c WHERE c.tenant_id = $1 FOR UPDATE;
                IF COALESCE(saved.revision, 0) <> $13 THEN RETURN 2; END IF;
                IF $11 = 2 AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_direct_settings s WHERE s.bounce_host IS NOT NULL)
                    THEN RETURN 9; END IF;
                IF $4 = 3 AND NOT __SCHEMA__.rystem_direct_allowed($1) THEN RETURN 3; END IF;
                IF $4 < 3 AND EXISTS (SELECT 1 FROM __SCHEMA__.email_transport_policies p WHERE p.tenant_id = $1
                        AND NOT CASE $4 WHEN 1 THEN p.allow_platform_relay ELSE p.allow_tenant_relay END) THEN RETURN 3; END IF;
                -- A saved password stays only with the destination and user it was entered for.
                IF $5 IS NOT NULL AND $9 IS NULL AND (saved.relay_secret IS NULL
                        OR (saved.relay_host, saved.relay_port, saved.relay_tls, saved.relay_username)
                            IS DISTINCT FROM ($5, $6, $7, $8)) THEN RETURN 6; END IF;
                IF $4 = 2 AND $5 IS NULL AND saved.relay_host IS NULL THEN RETURN 4; END IF;
                IF $9 IS NOT NULL AND ($5 IS NULL OR $6 IS NULL OR $7 IS NULL OR $8 IS NULL OR $10 IS NULL) THEN RETURN 5; END IF;
                IF saved.tenant_id IS NULL THEN
                    INSERT INTO __SCHEMA__.email_transport_configurations (tenant_id, selected_kind, relay_host, relay_port,
                        relay_tls, relay_username, relay_secret, relay_key_id, relay_credential_revision, return_path_mode,
                        retry_window_hours, revision)
                    VALUES ($1, $4, $5, $6, $7, $8, $9, $10, CASE WHEN $9 IS NULL THEN NULL ELSE 1 END, $11, $12, 1);
                ELSE
                    UPDATE __SCHEMA__.email_transport_configurations c SET selected_kind = $4, return_path_mode = $11,
                        retry_window_hours = $12, revision = $13 + 1, updated_at = clock_timestamp(),
                        relay_host = COALESCE($5, c.relay_host), relay_port = COALESCE($6, c.relay_port),
                        relay_tls = COALESCE($7, c.relay_tls), relay_username = COALESCE($8, c.relay_username),
                        relay_secret = COALESCE($9, c.relay_secret), relay_key_id = COALESCE($10, c.relay_key_id),
                        relay_credential_revision = CASE WHEN $9 IS NULL THEN c.relay_credential_revision ELSE $13 + 1 END
                    WHERE c.tenant_id = $1;
                END IF;
                INSERT INTO __SCHEMA__.email_transport_audit (tenant_id, actor_tenant_id, actor_administrator_id, action, selected_kind)
                VALUES ($1, $1, $2, 'transport.saved', $4);
                RETURN 0;
            END
            $function$;

        -- As at schema 47, with the same rule.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_relay_save(uuid, uuid, bigint, text, integer, smallint,
            text, bytea, text, smallint, bigint) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE saved __SCHEMA__.email_platform_relay%ROWTYPE;
            BEGIN
                IF NOT __SCHEMA__.rystem_platform_admin($1, $2, $3) THEN RETURN 1; END IF;
                IF $4 IS NULL OR $5 IS NULL OR $6 IS NULL OR $7 IS NULL OR $10 IS NULL OR $10 NOT IN (1, 2) OR $11 IS NULL OR $11 < 0
                    OR ($8 IS NULL) <> ($9 IS NULL) THEN RETURN 5; END IF;
                PERFORM pg_advisory_xact_lock(hashtextextended('rystem.transport.platform', 0));
                SELECT r.* INTO saved FROM __SCHEMA__.email_platform_relay r WHERE r.singleton FOR UPDATE;
                IF COALESCE(saved.revision, 0) <> $11 THEN RETURN 2; END IF;
                IF $10 = 2 AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_direct_settings s WHERE s.bounce_host IS NOT NULL)
                    THEN RETURN 9; END IF;
                IF $8 IS NULL AND (saved.relay_secret IS NULL
                        OR (saved.relay_host, saved.relay_port, saved.relay_tls, saved.relay_username)
                            IS DISTINCT FROM ($4, $5, $6, $7)) THEN RETURN 6; END IF;
                IF saved.singleton IS NULL THEN
                    INSERT INTO __SCHEMA__.email_platform_relay (relay_host, relay_port, relay_tls, relay_username,
                        relay_secret, relay_key_id, relay_credential_revision, return_path_mode, revision)
                    VALUES ($4, $5, $6, $7, $8, $9, 1, $10, 1);
                ELSE
                    UPDATE __SCHEMA__.email_platform_relay r SET relay_host = $4, relay_port = $5, relay_tls = $6,
                        relay_username = $7, relay_secret = COALESCE($8, r.relay_secret),
                        relay_key_id = COALESCE($9, r.relay_key_id),
                        relay_credential_revision = CASE WHEN $8 IS NULL THEN r.relay_credential_revision ELSE $11 + 1 END,
                        return_path_mode = $10, revision = $11 + 1, updated_at = clock_timestamp()
                    WHERE r.singleton;
                END IF;
                INSERT INTO __SCHEMA__.email_transport_audit (actor_tenant_id, actor_administrator_id, action)
                VALUES ($1, $2, 'platform_relay.saved');
                RETURN 0;
            END
            $function$;

        -- As at schema 62, and reports for relays in aligned mode.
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
                -- The same 30 days as the private report channel, and only the name the message left from. Only deliveries
                -- whose envelope sender carried the token: direct ones, and relays in aligned mode. Other relays report
                -- through the attested private channel, where the token travels as ENVID.
                IF NOT FOUND OR item.payload_purged_at IS NOT NULL OR item.recipients IS NULL
                    OR NOT right($2, length(item.domain_name) + 1) = '.' || item.domain_name THEN RETURN 0; END IF;
                IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_outbox_deliveries d WHERE d.tenant_id = unit.tenant
                        AND d.message_id = unit.message AND d.id = unit.unit AND d.return_path_token = $1
                        AND (d.kind = 3 OR d.return_path_aligned)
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
                -- Every recipient of one relay transaction sees the same token, so among several none can have another
                -- one suppressed.
                IF EXISTS (SELECT 1 FROM __SCHEMA__.email_outbox_recipients r
                        JOIN __SCHEMA__.email_outbox_deliveries d ON d.tenant_id = r.tenant_id AND d.message_id = r.message_id
                            AND d.id = r.delivery_id
                        WHERE r.tenant_id = unit.tenant AND r.message_id = unit.message AND r.delivery_id = unit.unit
                            AND d.kind <> 3 GROUP BY d.id HAVING count(*) > 1) THEN
                    outcome := least(outcome, 2);
                END IF;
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
        """;
}
