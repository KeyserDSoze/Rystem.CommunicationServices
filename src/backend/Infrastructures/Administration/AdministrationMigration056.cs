namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration056
{
    internal const string Sql = """
        -- Messages in the portal and portal test messages (002-US-06). A test has no API key: its origin says so.
        ALTER TABLE __SCHEMA__.email_outbox ADD COLUMN IF NOT EXISTS origin text NOT NULL DEFAULT 'api_key';
        ALTER TABLE __SCHEMA__.email_outbox ALTER COLUMN key_id DROP NOT NULL,
            DROP CONSTRAINT IF EXISTS email_outbox_origin,
            ADD CONSTRAINT email_outbox_origin CHECK (origin IN ('api_key', 'portal_test')
                AND (origin = 'api_key') = (key_id IS NOT NULL)
                AND (origin = 'api_key' OR (group_id IS NULL AND group_version IS NULL)));
        CREATE INDEX IF NOT EXISTS email_outbox_tenant_newest ON __SCHEMA__.email_outbox(tenant_id, created_at DESC, id DESC);

        ALTER TABLE __SCHEMA__.email_transport_audit ADD COLUMN IF NOT EXISTS message_id uuid,
            DROP CONSTRAINT IF EXISTS email_transport_audit_action_check,
            ADD CONSTRAINT email_transport_audit_action_check CHECK (action IN ('transport.saved', 'transport.tested',
                'policy.saved', 'platform_relay.saved', 'platform_relay.tested', 'message.test_sent'));

        -- tenant, sender. A sender that may send now, without any API key. No role is granted this function.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_outbox_sender_snapshot(uuid, uuid)
            RETURNS TABLE (domain_id uuid, address text, domain_name text, tenant_version bigint, sender_version bigint,
                domain_version bigint)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT d.id, s.address::text, d.name::text, t.lifecycle_version, s.version, d.authorization_version
            FROM __SCHEMA__.tenants t
            JOIN __SCHEMA__.email_senders s ON s.tenant_id = t.id AND s.id = $2
            JOIN __SCHEMA__.email_domains d ON d.tenant_id = s.tenant_id AND d.id = s.domain_id
            WHERE t.id = $1 AND t.active AND s.enabled AND d.enabled AND d.claimed AND NOT d.retired
                AND d.verified_until > clock_timestamp()
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_outbox_sender_snapshot(uuid, uuid) FROM PUBLIC;

        -- tenant, message. Whether what allowed the message at acceptance still does: the key and its grant for API
        -- mail, the organization, sender and domain for a portal test. No role is granted this function.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_outbox_send_current(uuid, uuid) RETURNS boolean
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT COALESCE((SELECT CASE e.origin
                    WHEN 'api_key' THEN __SCHEMA__.rystem_api_key_send_current(e.tenant_id, e.key_id, e.sender_id,
                        e.domain_id, e.sender_address, e.domain_name, e.tenant_version, e.sender_version,
                        e.domain_version, e.group_id, e.group_version)
                    ELSE EXISTS (SELECT 1 FROM __SCHEMA__.rystem_outbox_sender_snapshot(e.tenant_id, e.sender_id) s
                        WHERE s.domain_id = e.domain_id AND s.address COLLATE "C" = e.sender_address COLLATE "C"
                            AND s.domain_name COLLATE "C" = e.domain_name COLLATE "C"
                            AND s.tenant_version = e.tenant_version AND s.sender_version = e.sender_version
                            AND s.domain_version = e.domain_version) END
                FROM __SCHEMA__.email_outbox e WHERE e.tenant_id = $1 AND e.id = $2), false)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_outbox_send_current(uuid, uuid) FROM PUBLIC;

        -- As at schema 48, with the authorization check of the message's origin.
        -- tenant, message, unit, lease. Where the recorded kind goes now; never another kind.
        -- status: 0 selected, 1 not configured, 2 not allowed, 3 unavailable. A null host is the deployment relay.
        -- A message that may no longer be sent ends here, before anything is signed or connected.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_route(uuid, uuid, uuid, uuid)
            RETURNS TABLE (status integer, relay_host text, relay_port integer, relay_tls smallint, relay_username text,
                relay_secret bytea, relay_key_id text, relay_credential_revision bigint, revision bigint)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE item __SCHEMA__.email_outbox%ROWTYPE;
            BEGIN
                -- Tenant-first lock order, consistent with authorization and enqueue.
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 FOR UPDATE;
                SELECT e.* INTO item FROM __SCHEMA__.email_outbox e
                    JOIN __SCHEMA__.email_outbox_deliveries d ON d.tenant_id = e.tenant_id AND d.message_id = e.id
                    WHERE e.tenant_id = $1 AND e.id = $2 AND d.id = $3 AND d.lease_id = $4 AND d.state = 'leased'
                        AND d.lease_until > clock_timestamp()
                    FOR UPDATE OF e;
                IF NOT FOUND THEN RETURN; END IF;
                IF NOT __SCHEMA__.rystem_outbox_send_current(item.tenant_id, item.id) THEN
                    PERFORM __SCHEMA__.rystem_delivery_fail($1, $2, 'authorization_denied');
                    RETURN;
                END IF;
                -- A suppressed recipient stops an unsent message even while its relay cannot be reached.
                IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_outbox_deliveries d
                        WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.return_path_token IS NOT NULL)
                    AND (EXISTS (SELECT 1 FROM __SCHEMA__.email_bounce_holds h WHERE h.tenant_id = $1)
                        OR EXISTS (SELECT 1 FROM __SCHEMA__.email_outbox_recipients r
                            JOIN __SCHEMA__.email_recipient_suppressions s ON s.tenant_id = r.tenant_id
                                AND s.address = lower(item.recipients[r.ordinal] COLLATE "C")
                            WHERE r.tenant_id = $1 AND r.message_id = $2 AND r.state IN ('pending', 'deferred'))) THEN
                    PERFORM __SCHEMA__.rystem_delivery_fail($1, $2, 'recipient_suppressed');
                    RETURN;
                END IF;
                RETURN QUERY SELECT verdict.status,
                CASE WHEN verdict.status = 0 THEN COALESCE(c.relay_host, r.relay_host) END,
                CASE WHEN verdict.status = 0 THEN COALESCE(c.relay_port, r.relay_port) END,
                CASE WHEN verdict.status = 0 THEN COALESCE(c.relay_tls, r.relay_tls) END,
                CASE WHEN verdict.status = 0 THEN COALESCE(c.relay_username, r.relay_username) END,
                CASE WHEN verdict.status = 0 THEN COALESCE(c.relay_secret, r.relay_secret) END,
                CASE WHEN verdict.status = 0 THEN COALESCE(c.relay_key_id, r.relay_key_id) END,
                CASE WHEN verdict.status = 0 THEN COALESCE(c.relay_credential_revision, r.relay_credential_revision) END,
                COALESCE(c.revision, r.revision, 0)
            FROM __SCHEMA__.email_outbox_deliveries d
            LEFT JOIN __SCHEMA__.email_transport_policies p ON p.tenant_id = d.tenant_id
            LEFT JOIN __SCHEMA__.email_transport_configurations c ON c.tenant_id = d.tenant_id AND d.kind = 2
            LEFT JOIN __SCHEMA__.email_platform_relay r ON r.singleton AND d.kind = 1
            CROSS JOIN LATERAL (SELECT CASE
                    WHEN d.kind = 3 THEN 3
                    WHEN NOT CASE d.kind WHEN 1 THEN COALESCE(p.allow_platform_relay, true)
                        ELSE COALESCE(p.allow_tenant_relay, true) END THEN 2
                    WHEN d.kind = 2 AND c.relay_secret IS NULL THEN 1
                    ELSE 0 END AS status) verdict
            WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.id = $3 AND d.lease_id = $4 AND d.state = 'leased'
                AND d.lease_until > clock_timestamp();
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_delivery_route(uuid, uuid, uuid, uuid) FROM PUBLIC;

        -- tenant, message, unit, lease, DKIM key, domain version, publication version, route revision.
        -- The durable handoff fence: no row means that nothing may be sent.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_begin(uuid, uuid, uuid, uuid, uuid, bigint, bigint, bigint)
            RETURNS TABLE (return_path_token uuid, ordinals integer[])
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            #variable_conflict use_column
            DECLARE item __SCHEMA__.email_outbox%ROWTYPE; unit __SCHEMA__.email_outbox_deliveries%ROWTYPE;
                suppressed integer[]; handed boolean; token uuid; route record;
            BEGIN
                -- Tenant-first lock order, consistent with authorization and enqueue.
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 FOR UPDATE;
                IF NOT FOUND THEN RETURN; END IF;
                SELECT * INTO item FROM __SCHEMA__.email_outbox e WHERE e.tenant_id = $1 AND e.id = $2 FOR UPDATE;
                IF NOT FOUND THEN RETURN; END IF;
                SELECT * INTO unit FROM __SCHEMA__.email_outbox_deliveries d WHERE d.tenant_id = $1 AND d.message_id = $2
                    AND d.id = $3 AND d.lease_id = $4 AND d.state = 'leased' FOR UPDATE;
                IF NOT FOUND OR unit.lease_until <= clock_timestamp() THEN RETURN; END IF;
                IF NOT __SCHEMA__.rystem_outbox_send_current(item.tenant_id, item.id) THEN
                    PERFORM __SCHEMA__.rystem_delivery_fail($1, $2, 'authorization_denied');
                    RETURN;
                END IF;
                suppressed := ARRAY(SELECT r.ordinal FROM __SCHEMA__.email_outbox_recipients r
                    WHERE r.tenant_id = $1 AND r.message_id = $2 AND r.state IN ('pending', 'deferred')
                        AND (EXISTS (SELECT 1 FROM __SCHEMA__.email_bounce_holds h WHERE h.tenant_id = $1)
                            OR EXISTS (SELECT 1 FROM __SCHEMA__.email_recipient_suppressions s WHERE s.tenant_id = $1
                                AND s.address = lower(item.recipients[r.ordinal] COLLATE "C"))));
                handed := EXISTS (SELECT 1 FROM __SCHEMA__.email_outbox_deliveries d
                    WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.return_path_token IS NOT NULL);
                -- Before anything has left, one suppressed recipient stops the whole message.
                IF NOT handed AND cardinality(suppressed) > 0 THEN
                    PERFORM __SCHEMA__.rystem_delivery_fail($1, $2, 'recipient_suppressed');
                    RETURN;
                END IF;
                SELECT * INTO route FROM __SCHEMA__.rystem_delivery_route($1, $2, $3, $4);
                IF NOT FOUND OR route.status <> 0 OR route.revision IS DISTINCT FROM $8 THEN RETURN; END IF;
                -- The exact signing identity and publication revision, under the same tenant lock.
                IF $5 IS NULL OR $6 IS NULL OR $7 IS NULL OR $6 <> item.domain_version
                    OR NOT __SCHEMA__.rystem_dkim_signing_current(item.tenant_id, item.domain_id, $5, $6, $7)
                    THEN RETURN; END IF;
                IF cardinality(suppressed) > 0 THEN
                    UPDATE __SCHEMA__.email_outbox_recipients r SET state = 'failed', updated_at = clock_timestamp()
                        WHERE r.tenant_id = $1 AND r.message_id = $2 AND r.delivery_id = $3 AND r.ordinal = ANY(suppressed);
                    PERFORM __SCHEMA__.rystem_delivery_settle($1, $2, $3);
                    IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_outbox_recipients r WHERE r.tenant_id = $1
                            AND r.message_id = $2 AND r.delivery_id = $3 AND r.state IN ('pending', 'deferred')) THEN
                        UPDATE __SCHEMA__.email_outbox_deliveries d SET reason = 'recipient_suppressed'
                            WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.id = $3;
                        PERFORM __SCHEMA__.rystem_delivery_refresh($1, $2);
                        RETURN;
                    END IF;
                END IF;
                IF unit.lease_until <= clock_timestamp() THEN RETURN; END IF;
                token := COALESCE(unit.return_path_token, gen_random_uuid());
                UPDATE __SCHEMA__.email_outbox_deliveries d SET state = 'handing_off',
                        lease_until = clock_timestamp() + interval '7 minutes', return_path_token = token
                    WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.id = $3;
                PERFORM __SCHEMA__.rystem_delivery_refresh($1, $2);
                RETURN QUERY SELECT token, ARRAY(SELECT r.ordinal FROM __SCHEMA__.email_outbox_recipients r
                    WHERE r.tenant_id = $1 AND r.message_id = $2 AND r.delivery_id = $3 AND r.state IN ('pending', 'deferred')
                    ORDER BY r.ordinal);
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_delivery_begin(uuid, uuid, uuid, uuid, uuid, bigint, bigint, bigint) FROM PUBLIC;

        -- tenant, actor, version, sender. status: 0 may send, 1 forbidden, 2 sender not ready.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_admin_test_sender(uuid, uuid, bigint, uuid)
            RETURNS TABLE (status integer, address text)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT CASE WHEN NOT __SCHEMA__.rystem_transport_admin($1, $2, $3) THEN 1 WHEN s.address IS NULL THEN 2
                    ELSE 0 END, s.address
            FROM (SELECT 1) one
            LEFT JOIN LATERAL (SELECT x.address FROM __SCHEMA__.rystem_outbox_sender_snapshot($1, $4) x
                WHERE __SCHEMA__.rystem_transport_admin($1, $2, $3)) s ON true
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_admin_test_sender(uuid, uuid, bigint, uuid) FROM PUBLIC;

        -- tenant, actor, version, sender, address, idempotency, fingerprint, recipient, subject, text.
        -- status: 0 accepted, 1 forbidden, 2 sender not ready, 3 transport not configured, 4 recipient suppressed,
        -- 5 sending on hold, 6 test limit (ten in any hour), 7 minute budget used up, 8 capacity, 9 invalid.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_admin_outbox_test_enqueue(uuid, uuid, bigint, uuid, text, text,
            bytea, text, text, text)
            RETURNS TABLE (status integer, message_id uuid, retry_seconds integer)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            #variable_conflict use_column
            DECLARE sender record; selected smallint; window_hours integer; used integer; oldest timestamptz;
                instant timestamptz; budget_start timestamptz; budget_used integer; new_id uuid; unit_id uuid;
            BEGIN
                IF NOT __SCHEMA__.rystem_transport_admin($1, $2, $3)
                    THEN RETURN QUERY SELECT 1, NULL::uuid, NULL::integer; RETURN; END IF;
                IF $5 IS NULL OR $6 IS NULL OR $6 COLLATE "C" !~ '^[A-Za-z0-9._-]{1,128}$'
                    OR $7 IS NULL OR octet_length($7) <> 32
                    OR $8 IS NULL OR octet_length($8) NOT BETWEEN 3 AND 254 OR $8 ~ '[[:space:][:cntrl:]]'
                    OR $9 IS NULL OR octet_length($9) NOT BETWEEN 1 AND 200 OR $9 ~ '[[:cntrl:]]'
                    OR $10 IS NULL OR octet_length($10) NOT BETWEEN 1 AND 32768 OR strpos($10, chr(13)) > 0
                    THEN RETURN QUERY SELECT 9, NULL::uuid, NULL::integer; RETURN; END IF;
                -- The same tenant lock as API acceptance, so limits, suppression and authorization cannot race.
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 AND t.active FOR UPDATE;
                IF NOT FOUND THEN RETURN QUERY SELECT 1, NULL::uuid, NULL::integer; RETURN; END IF;
                SELECT * INTO sender FROM __SCHEMA__.rystem_outbox_sender_snapshot($1, $4) s
                    WHERE s.address COLLATE "C" = $5 COLLATE "C";
                IF NOT FOUND THEN RETURN QUERY SELECT 2, NULL::uuid, NULL::integer; RETURN; END IF;
                SELECT c.selected_kind, c.retry_window_hours INTO selected, window_hours
                    FROM __SCHEMA__.email_transport_configurations c
                    LEFT JOIN __SCHEMA__.email_transport_policies p ON p.tenant_id = c.tenant_id
                    WHERE c.tenant_id = $1 AND (c.selected_kind = 1 AND COALESCE(p.allow_platform_relay, true)
                        OR c.selected_kind = 2 AND COALESCE(p.allow_tenant_relay, true) AND c.relay_secret IS NOT NULL);
                IF NOT FOUND THEN RETURN QUERY SELECT 3, NULL::uuid, NULL::integer; RETURN; END IF;
                IF EXISTS (SELECT 1 FROM __SCHEMA__.email_bounce_holds h WHERE h.tenant_id = $1)
                    THEN RETURN QUERY SELECT 5, NULL::uuid, NULL::integer; RETURN; END IF;
                IF EXISTS (SELECT 1 FROM __SCHEMA__.email_recipient_suppressions s
                        WHERE s.tenant_id = $1 AND s.address = lower($8 COLLATE "C"))
                    THEN RETURN QUERY SELECT 4, NULL::uuid, NULL::integer; RETURN; END IF;
                instant := clock_timestamp();
                SELECT count(*), min(e.created_at) INTO used, oldest FROM __SCHEMA__.email_outbox e
                    WHERE e.tenant_id = $1 AND e.origin = 'portal_test' AND e.created_at > instant - interval '1 hour';
                IF used >= 10 THEN
                    RETURN QUERY SELECT 6, NULL::uuid,
                        ceil(extract(epoch FROM oldest + interval '1 hour' - instant))::integer;
                    RETURN;
                END IF;
                IF (SELECT count(*) FROM __SCHEMA__.email_outbox e
                        WHERE e.tenant_id = $1 AND e.state IN ('pending', 'leased', 'handing_off')) >= 10000
                    THEN RETURN QUERY SELECT 8, NULL::uuid, NULL::integer; RETURN; END IF;
                -- The organization's minute budget of API mail; there is no key to charge.
                SELECT b.started_at, b.attempts INTO budget_start, budget_used
                    FROM __SCHEMA__.email_send_tenant_budget b WHERE b.tenant_id = $1;
                IF NOT FOUND OR budget_start <= instant - interval '1 minute' THEN
                    budget_start := instant;
                    budget_used := 0;
                END IF;
                IF budget_used >= 200 THEN RETURN QUERY SELECT 7, NULL::uuid, NULL::integer; RETURN; END IF;
                INSERT INTO __SCHEMA__.email_send_tenant_budget(tenant_id, started_at, attempts)
                    VALUES ($1, budget_start, budget_used + 1)
                    ON CONFLICT (tenant_id) DO UPDATE SET started_at = EXCLUDED.started_at, attempts = EXCLUDED.attempts;
                new_id := gen_random_uuid();
                unit_id := gen_random_uuid();
                INSERT INTO __SCHEMA__.email_outbox(tenant_id, id, origin, sender_id, domain_id, sender_address,
                        domain_name, tenant_version, sender_version, domain_version, idempotency_key, fingerprint,
                        fingerprint_version, recipients, subject, text_body, from_display_name)
                    VALUES ($1, new_id, 'portal_test', $4, sender.domain_id, sender.address, sender.domain_name,
                        sender.tenant_version, sender.sender_version, sender.domain_version, $6, $7, 1,
                        ARRAY[$8], $9, $10,
                        (SELECT s.display_name FROM __SCHEMA__.email_senders s WHERE s.tenant_id = $1 AND s.id = $4));
                INSERT INTO __SCHEMA__.email_outbox_deliveries(tenant_id, message_id, id, kind, expires_at)
                    VALUES ($1, new_id, unit_id, selected, instant + make_interval(hours => window_hours));
                INSERT INTO __SCHEMA__.email_outbox_recipients(tenant_id, message_id, ordinal, delivery_id)
                    VALUES ($1, new_id, 1, unit_id);
                -- No address in the audit.
                INSERT INTO __SCHEMA__.email_transport_audit (tenant_id, actor_tenant_id, actor_administrator_id, action,
                        selected_kind, message_id)
                    VALUES ($1, $1, $2, 'message.test_sent', selected, new_id);
                RETURN QUERY SELECT 0, new_id, NULL::integer;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_admin_outbox_test_enqueue(uuid, uuid, bigint, uuid, text, text, bytea, text, text, text) FROM PUBLIC;

        -- tenant, actor, version, message, state, sender, from, to, after, limit. Newest first, never a body.
        -- With a message, only that one. After a cursor, only older ones; subject and addresses only while retained.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_admin_message_list(uuid, uuid, bigint, uuid, text, uuid,
            timestamptz, timestamptz, uuid, integer)
            RETURNS TABLE (message_id uuid, created_at timestamptz, completed_at timestamptz, origin text, state text,
                failure_code text, sender_id uuid, sender_address text, subject text, retained boolean,
                recipients jsonb, deliveries jsonb)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT e.id, e.created_at, e.completed_at, e.origin,
                CASE e.state WHEN 'leased' THEN 'sending' WHEN 'handing_off' THEN 'sending'
                    WHEN 'sent' THEN 'accepted_by_transport' ELSE e.state END,
                e.failure_code, e.sender_id, e.sender_address::text, e.subject::text, e.payload_purged_at IS NULL,
                (SELECT COALESCE(jsonb_agg(jsonb_build_object(
                        'address', e.recipients[r.ordinal],
                        'kind', CASE WHEN e.to_count IS NULL OR r.ordinal <= e.to_count THEN 'to'
                            WHEN r.ordinal <= e.to_count + COALESCE(e.cc_count, 0) THEN 'cc' ELSE 'bcc' END,
                        'state', r.state, 'replyCode', r.reply_code, 'enhancedStatus', r.enhanced_status,
                        'updatedAt', r.updated_at,
                        'bounce', CASE b.kind WHEN 2 THEN 'bounced' WHEN 1 THEN 'delayed' END)
                        ORDER BY r.ordinal), '[]'::jsonb)
                    FROM __SCHEMA__.email_outbox_recipients r
                    LEFT JOIN __SCHEMA__.email_recipient_bounces b ON b.tenant_id = r.tenant_id
                        AND b.message_id = r.message_id AND b.recipient_index = r.ordinal
                    WHERE r.tenant_id = e.tenant_id AND r.message_id = e.id),
                (SELECT COALESCE(jsonb_agg(jsonb_build_object(
                        'transport', CASE d.kind WHEN 1 THEN 'platform_relay' WHEN 2 THEN 'tenant_relay' ELSE 'direct' END,
                        'state', d.state, 'attempts', d.attempts,
                        'nextAttemptAt', CASE WHEN d.state = 'pending' THEN d.next_attempt_at END,
                        'expiresAt', d.expires_at, 'reason', d.reason, 'replyCode', d.reply_code,
                        'enhancedStatus', d.enhanced_status, 'completedAt', d.completed_at)
                        ORDER BY d.id), '[]'::jsonb)
                    FROM __SCHEMA__.email_outbox_deliveries d
                    WHERE d.tenant_id = e.tenant_id AND d.message_id = e.id)
            FROM __SCHEMA__.email_outbox e
            WHERE e.tenant_id = $1 AND __SCHEMA__.rystem_transport_admin($1, $2, $3)
                AND ($4 IS NULL OR e.id = $4)
                AND ($5 IS NULL OR e.state = ANY(CASE $5 WHEN 'sending' THEN ARRAY['leased', 'handing_off']
                    WHEN 'accepted_by_transport' THEN ARRAY['sent'] ELSE ARRAY[$5] END))
                AND ($6 IS NULL OR e.sender_id = $6)
                AND ($7 IS NULL OR e.created_at >= $7)
                AND ($8 IS NULL OR e.created_at < $8)
                AND ($9 IS NULL OR (e.created_at, e.id) < (SELECT c.created_at, c.id FROM __SCHEMA__.email_outbox c
                    WHERE c.tenant_id = $1 AND c.id = $9))
            ORDER BY e.created_at DESC, e.id DESC
            LIMIT least(greatest($10, 1), 101)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_admin_message_list(uuid, uuid, bigint, uuid, text, uuid, timestamptz, timestamptz, uuid, integer) FROM PUBLIC;
        """;
}
