namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration048
{
    internal const string Sql = """
        -- A message is delivered as units with their own schedule, and every recipient keeps its own result (002).
        -- email_outbox.state is derived from the units. Relay mail has one unit for all recipients.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_outbox_deliveries (
            tenant_id uuid NOT NULL,
            message_id uuid NOT NULL,
            id uuid NOT NULL DEFAULT gen_random_uuid(),
            kind smallint NOT NULL CHECK (kind IN (1, 2, 3)),
            state text NOT NULL DEFAULT 'pending' CHECK (state IN ('pending', 'leased', 'handing_off', 'accepted',
                'rejected', 'uncertain', 'expired', 'failed')),
            attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
            next_attempt_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            expires_at timestamptz NOT NULL,
            lease_id uuid,
            lease_until timestamptz,
            -- Set by the first handoff: from then on a message may have left.
            return_path_token uuid,
            reply_code smallint CHECK (reply_code BETWEEN 200 AND 599),
            enhanced_status text CHECK (enhanced_status ~ '^[245]\.[0-9]{1,3}\.[0-9]{1,3}$'),
            reason text CHECK (reason ~ '^[a-z_]{1,64}$'),
            completed_at timestamptz,
            PRIMARY KEY (tenant_id, message_id, id),
            FOREIGN KEY (tenant_id, message_id) REFERENCES __SCHEMA__.email_outbox(tenant_id, id) ON DELETE CASCADE,
            CONSTRAINT delivery_lease CHECK (
                (state IN ('leased', 'handing_off') AND lease_id IS NOT NULL AND lease_until IS NOT NULL)
                OR (state NOT IN ('leased', 'handing_off') AND lease_id IS NULL AND lease_until IS NULL)),
            CONSTRAINT delivery_terminal CHECK ((state IN ('pending', 'leased', 'handing_off')) = (completed_at IS NULL)),
            CONSTRAINT delivery_token CHECK (return_path_token <> message_id)
        );
        CREATE INDEX IF NOT EXISTS email_outbox_deliveries_due ON __SCHEMA__.email_outbox_deliveries(next_attempt_at)
            WHERE state = 'pending';
        CREATE INDEX IF NOT EXISTS email_outbox_deliveries_expiry ON __SCHEMA__.email_outbox_deliveries(expires_at)
            WHERE state = 'pending';
        CREATE INDEX IF NOT EXISTS email_outbox_deliveries_leased ON __SCHEMA__.email_outbox_deliveries(lease_until)
            WHERE state IN ('leased', 'handing_off');
        CREATE UNIQUE INDEX IF NOT EXISTS email_outbox_deliveries_token
            ON __SCHEMA__.email_outbox_deliveries(return_path_token) WHERE return_path_token IS NOT NULL;

        -- Addresses stay in the message row; ordinal is the position in its recipient list.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_outbox_recipients (
            tenant_id uuid NOT NULL,
            message_id uuid NOT NULL,
            ordinal integer NOT NULL CHECK (ordinal BETWEEN 1 AND 20),
            delivery_id uuid NOT NULL,
            state text NOT NULL DEFAULT 'pending' CHECK (state IN ('pending', 'deferred', 'accepted', 'rejected',
                'expired', 'failed', 'uncertain')),
            reply_code smallint CHECK (reply_code BETWEEN 200 AND 599),
            enhanced_status text CHECK (enhanced_status ~ '^[245]\.[0-9]{1,3}\.[0-9]{1,3}$'),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (tenant_id, message_id, ordinal),
            FOREIGN KEY (tenant_id, message_id, delivery_id)
                REFERENCES __SCHEMA__.email_outbox_deliveries(tenant_id, message_id, id) ON DELETE CASCADE
        );
        REVOKE ALL ON __SCHEMA__.email_outbox_deliveries, __SCHEMA__.email_outbox_recipients FROM PUBLIC;

        -- The retry window replaces the five-attempt limit, and leases move to the units.
        ALTER TABLE __SCHEMA__.email_outbox
            DROP CONSTRAINT IF EXISTS outbox_lease,
            DROP CONSTRAINT IF EXISTS email_outbox_attempt_count_check,
            DROP CONSTRAINT IF EXISTS email_outbox_attempts,
            ADD CONSTRAINT email_outbox_attempts CHECK (attempt_count >= 0),
            DROP CONSTRAINT IF EXISTS email_outbox_failure_code_check,
            ADD CONSTRAINT email_outbox_failure_code_check CHECK (failure_code IN ('retry_exhausted', 'handoff_unknown',
                'authorization_denied', 'permanent_failure', 'recipient_suppressed', 'expired')),
            DROP CONSTRAINT IF EXISTS outbox_failure,
            ADD CONSTRAINT outbox_failure CHECK (
                (state = 'failed' AND failure_code IS NOT NULL AND failure_code IN ('retry_exhausted',
                    'authorization_denied', 'permanent_failure', 'recipient_suppressed', 'expired'))
                OR (state = 'uncertain' AND failure_code IS NOT NULL AND failure_code = 'handoff_unknown')
                OR (state NOT IN ('failed', 'uncertain') AND failure_code IS NULL));
        DROP INDEX IF EXISTS __SCHEMA__.email_outbox_due;
        DROP INDEX IF EXISTS __SCHEMA__.email_outbox_expired;

        -- Every earlier message was for the platform relay. A handoff interrupted by the upgrade may have left.
        INSERT INTO __SCHEMA__.email_outbox_deliveries(tenant_id, message_id, kind, state, attempts, next_attempt_at,
            expires_at, reason, completed_at)
        SELECT e.tenant_id, e.id, 1,
            CASE e.state WHEN 'pending' THEN 'pending' WHEN 'leased' THEN 'pending' WHEN 'handing_off' THEN 'uncertain'
                WHEN 'sent' THEN 'accepted' WHEN 'uncertain' THEN 'uncertain' ELSE 'failed' END,
            e.attempt_count, e.next_attempt_at,
            CASE WHEN e.state IN ('pending', 'leased')
                THEN greatest(e.created_at + interval '120 hours', clock_timestamp() + interval '24 hours')
                ELSE e.created_at + interval '120 hours' END,
            CASE WHEN e.state = 'handing_off' THEN 'handoff_unknown' ELSE e.failure_code END,
            CASE WHEN e.state IN ('pending', 'leased') THEN NULL ELSE COALESCE(e.completed_at, clock_timestamp()) END
        FROM __SCHEMA__.email_outbox e
        WHERE NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_outbox_deliveries d
            WHERE d.tenant_id = e.tenant_id AND d.message_id = e.id);

        INSERT INTO __SCHEMA__.email_outbox_recipients(tenant_id, message_id, ordinal, delivery_id, state)
        SELECT d.tenant_id, d.message_id, g.ordinal, d.id,
            CASE d.state WHEN 'accepted' THEN 'accepted' WHEN 'uncertain' THEN 'uncertain' WHEN 'failed' THEN 'failed'
                ELSE 'pending' END
        FROM __SCHEMA__.email_outbox_deliveries d
        JOIN __SCHEMA__.email_outbox e ON e.tenant_id = d.tenant_id AND e.id = d.message_id
        CROSS JOIN LATERAL generate_subscripts(e.recipients, 1) AS g(ordinal)
        WHERE NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_outbox_recipients r
            WHERE r.tenant_id = d.tenant_id AND r.message_id = d.message_id);

        -- Only rows of the earlier worker carry a lease on the message.
        UPDATE __SCHEMA__.email_outbox SET state = 'pending', lease_id = NULL, lease_until = NULL
            WHERE state = 'leased' AND lease_id IS NOT NULL;
        UPDATE __SCHEMA__.email_outbox SET state = 'uncertain', failure_code = 'handoff_unknown',
                completed_at = clock_timestamp(), lease_id = NULL, lease_until = NULL
            WHERE state = 'handing_off' AND lease_id IS NOT NULL;

        -- The feedback correlation belongs to a unit.
        DO $token$
        BEGIN
            IF EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid = '__SCHEMA__.email_outbox'::regclass
                    AND a.attname = 'feedback_token' AND NOT a.attisdropped) THEN
                UPDATE __SCHEMA__.email_outbox_deliveries d SET return_path_token = e.feedback_token
                    FROM __SCHEMA__.email_outbox e
                    WHERE e.tenant_id = d.tenant_id AND e.id = d.message_id AND e.feedback_token IS NOT NULL;
                ALTER TABLE __SCHEMA__.email_outbox
                    DROP CONSTRAINT IF EXISTS email_outbox_feedback_scope,
                    DROP COLUMN feedback_token;
            END IF;
        END
        $token$;

        DROP FUNCTION IF EXISTS __SCHEMA__.rystem_api_key_outbox_worker_claim();
        DROP FUNCTION IF EXISTS __SCHEMA__.rystem_api_key_outbox_worker_begin(uuid,uuid,uuid,uuid,bigint,bigint);
        DROP FUNCTION IF EXISTS __SCHEMA__.rystem_api_key_outbox_worker_complete(uuid,uuid,uuid,integer);

        -- tenant, message. The message status of 002-FR-015. No role is granted this function.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_refresh(uuid, uuid) RETURNS void
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            WITH units AS (
                SELECT CASE WHEN bool_or(d.state = 'handing_off') THEN 'handing_off'
                        WHEN bool_or(d.state = 'leased') THEN 'leased' WHEN bool_or(d.state = 'pending') THEN 'pending'
                        WHEN bool_or(d.state = 'uncertain') THEN 'uncertain' WHEN bool_or(d.state = 'accepted') THEN 'sent'
                        ELSE 'failed' END AS state,
                    max(d.attempts) AS attempts,
                    CASE WHEN bool_or(d.reason = 'authorization_denied') THEN 'authorization_denied'
                        WHEN bool_or(d.reason = 'recipient_suppressed') THEN 'recipient_suppressed'
                        WHEN bool_or(d.state = 'expired') THEN 'expired' ELSE 'permanent_failure' END AS failure
                FROM __SCHEMA__.email_outbox_deliveries d WHERE d.tenant_id = $1 AND d.message_id = $2 HAVING count(*) > 0
            )
            UPDATE __SCHEMA__.email_outbox e SET state = u.state, attempt_count = u.attempts,
                failure_code = CASE u.state WHEN 'failed' THEN u.failure WHEN 'uncertain' THEN 'handoff_unknown' END,
                completed_at = CASE WHEN u.state IN ('sent', 'failed', 'uncertain')
                    THEN COALESCE(e.completed_at, clock_timestamp()) END
            FROM units u WHERE e.tenant_id = $1 AND e.id = $2
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_delivery_refresh(uuid, uuid) FROM PUBLIC;

        -- tenant, message, unit. Closes a unit once no recipient waits; same precedence as DeliveryOutcomes.Unit.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_settle(uuid, uuid, uuid) RETURNS void
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            UPDATE __SCHEMA__.email_outbox_deliveries d SET state = outcome.state, completed_at = clock_timestamp(),
                lease_id = NULL, lease_until = NULL
            FROM (
                SELECT CASE WHEN bool_or(r.state = 'uncertain') THEN 'uncertain'
                        WHEN bool_or(r.state = 'accepted') THEN 'accepted' WHEN bool_or(r.state = 'failed') THEN 'failed'
                        WHEN bool_or(r.state = 'expired') THEN 'expired' ELSE 'rejected' END AS state
                FROM __SCHEMA__.email_outbox_recipients r
                WHERE r.tenant_id = $1 AND r.message_id = $2 AND r.delivery_id = $3
                HAVING NOT bool_or(r.state IN ('pending', 'deferred'))
            ) outcome
            WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.id = $3 AND d.state IN ('pending', 'leased', 'handing_off')
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_delivery_settle(uuid, uuid, uuid) FROM PUBLIC;

        -- tenant, message, reason. Ends everything not yet handed off, before anything more can leave.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_fail(uuid, uuid, text) RETURNS void
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE unit record;
            BEGIN
                FOR unit IN SELECT d.id FROM __SCHEMA__.email_outbox_deliveries d
                    WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.state IN ('pending', 'leased') FOR UPDATE
                LOOP
                    UPDATE __SCHEMA__.email_outbox_recipients r SET state = 'failed', updated_at = clock_timestamp()
                        WHERE r.tenant_id = $1 AND r.message_id = $2 AND r.delivery_id = unit.id
                            AND r.state IN ('pending', 'deferred');
                    UPDATE __SCHEMA__.email_outbox_deliveries d SET reason = $3
                        WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.id = unit.id;
                    PERFORM __SCHEMA__.rystem_delivery_settle($1, $2, unit.id);
                END LOOP;
                PERFORM __SCHEMA__.rystem_delivery_refresh($1, $2);
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_delivery_fail(uuid, uuid, text) FROM PUBLIC;

        -- tenant, lower-case address, message. Suppression with delivery evidence: 1 recorded, 3 with tenant hold.
        -- The caller holds the tenant lock. No role is granted this function.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_suppression_record(uuid, text, uuid) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF EXISTS (SELECT 1 FROM __SCHEMA__.email_recipient_suppressions s WHERE s.tenant_id = $1 AND s.address = $2 COLLATE "C") THEN
                    -- Preserve original manual actor/time, but hard evidence permanently prevents release.
                    UPDATE __SCHEMA__.email_recipient_suppressions s SET source_message_id = $3,
                        release_allowed = false, revision = gen_random_uuid()
                        WHERE s.tenant_id = $1 AND s.address = $2 COLLATE "C" AND s.source_message_id IS NULL;
                    RETURN 1;
                END IF;
                IF (SELECT count(*) FROM __SCHEMA__.email_recipient_suppressions s WHERE s.tenant_id = $1) >= 10000 THEN
                    INSERT INTO __SCHEMA__.email_bounce_holds(tenant_id) VALUES ($1) ON CONFLICT DO NOTHING;
                    IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_bounce_overflow v WHERE v.tenant_id = $1 AND v.address = $2 COLLATE "C") THEN
                        IF (SELECT count(*) FROM __SCHEMA__.email_bounce_overflow v WHERE v.tenant_id = $1) >= 10000 THEN
                            UPDATE __SCHEMA__.email_bounce_holds h SET evidence_complete = false WHERE h.tenant_id = $1;
                        ELSE
                            INSERT INTO __SCHEMA__.email_bounce_overflow(tenant_id, address, source_message_id)
                                VALUES ($1, $2, $3);
                        END IF;
                    END IF;
                    RETURN 3;
                END IF;
                INSERT INTO __SCHEMA__.email_recipient_suppressions(tenant_id, address, source_message_id, release_allowed)
                    VALUES ($1, $2, $3, false);
                RETURN 1;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_suppression_record(uuid, text, uuid) FROM PUBLIC;

        -- One due unit of the given kinds, after bounded lease recovery and expiry.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_claim(integer[])
            RETURNS TABLE (tenant_id uuid, message_id uuid, delivery_id uuid, lease_id uuid, lease_until timestamptz,
                kind smallint, attempts integer, ordinals integer[], key_id uuid, sender_id uuid, domain_id uuid,
                sender_address text, domain_name text, tenant_version bigint, sender_version bigint, domain_version bigint,
                group_id uuid, group_version bigint, idempotency_key text, fingerprint bytea, recipients text[],
                subject text, text_body text, html_body text, to_count integer, cc_count integer, reply_to text[],
                from_display_name text)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE item record; target record;
            BEGIN
                -- A unit whose handoff may have started is never retried.
                FOR item IN SELECT d.tenant_id AS tenant, d.message_id AS message, d.id AS unit, d.state AS stage
                    FROM __SCHEMA__.email_outbox_deliveries d
                    JOIN __SCHEMA__.email_outbox e ON e.tenant_id = d.tenant_id AND e.id = d.message_id
                    WHERE d.state IN ('leased', 'handing_off') AND d.lease_until <= clock_timestamp()
                    ORDER BY d.lease_until LIMIT 100 FOR UPDATE OF e, d SKIP LOCKED
                LOOP
                    IF item.stage = 'handing_off' THEN
                        UPDATE __SCHEMA__.email_outbox_recipients r SET state = 'uncertain', updated_at = clock_timestamp()
                            WHERE r.tenant_id = item.tenant AND r.message_id = item.message AND r.delivery_id = item.unit
                                AND r.state IN ('pending', 'deferred');
                        UPDATE __SCHEMA__.email_outbox_deliveries d SET state = 'uncertain', reason = 'handoff_unknown',
                                completed_at = clock_timestamp(), lease_id = NULL, lease_until = NULL
                            WHERE d.tenant_id = item.tenant AND d.message_id = item.message AND d.id = item.unit;
                    ELSE
                        UPDATE __SCHEMA__.email_outbox_deliveries d SET state = 'pending',
                                next_attempt_at = clock_timestamp() + interval '1 minute', lease_id = NULL, lease_until = NULL
                            WHERE d.tenant_id = item.tenant AND d.message_id = item.message AND d.id = item.unit;
                    END IF;
                    PERFORM __SCHEMA__.rystem_delivery_refresh(item.tenant, item.message);
                END LOOP;

                FOR item IN SELECT d.tenant_id AS tenant, d.message_id AS message, d.id AS unit
                    FROM __SCHEMA__.email_outbox_deliveries d
                    JOIN __SCHEMA__.email_outbox e ON e.tenant_id = d.tenant_id AND e.id = d.message_id
                    WHERE d.state = 'pending' AND d.expires_at <= clock_timestamp()
                    ORDER BY d.expires_at LIMIT 100 FOR UPDATE OF e, d SKIP LOCKED
                LOOP
                    UPDATE __SCHEMA__.email_outbox_recipients r SET state = 'expired', updated_at = clock_timestamp()
                        WHERE r.tenant_id = item.tenant AND r.message_id = item.message AND r.delivery_id = item.unit
                            AND r.state IN ('pending', 'deferred');
                    UPDATE __SCHEMA__.email_outbox_deliveries d SET reason = 'expired'
                        WHERE d.tenant_id = item.tenant AND d.message_id = item.message AND d.id = item.unit;
                    PERFORM __SCHEMA__.rystem_delivery_settle(item.tenant, item.message, item.unit);
                    PERFORM __SCHEMA__.rystem_delivery_refresh(item.tenant, item.message);
                END LOOP;

                SELECT d.tenant_id AS tenant, d.message_id AS message, d.id AS unit INTO target
                    FROM __SCHEMA__.email_outbox_deliveries d
                    JOIN __SCHEMA__.email_outbox e ON e.tenant_id = d.tenant_id AND e.id = d.message_id
                    WHERE d.state = 'pending' AND d.kind = ANY($1) AND d.next_attempt_at <= clock_timestamp()
                        AND d.expires_at > clock_timestamp()
                    ORDER BY d.next_attempt_at, e.created_at, e.id LIMIT 1 FOR UPDATE OF e, d SKIP LOCKED;
                IF NOT FOUND THEN RETURN; END IF;
                UPDATE __SCHEMA__.email_outbox_deliveries d SET state = 'leased', attempts = d.attempts + 1,
                        lease_id = gen_random_uuid(), lease_until = clock_timestamp() + interval '2 minutes'
                    WHERE d.tenant_id = target.tenant AND d.message_id = target.message AND d.id = target.unit;
                PERFORM __SCHEMA__.rystem_delivery_refresh(target.tenant, target.message);
                RETURN QUERY
                    SELECT d.tenant_id, d.message_id, d.id, d.lease_id, d.lease_until, d.kind, d.attempts,
                        ARRAY(SELECT r.ordinal FROM __SCHEMA__.email_outbox_recipients r
                            WHERE r.tenant_id = d.tenant_id AND r.message_id = d.message_id AND r.delivery_id = d.id
                                AND r.state IN ('pending', 'deferred') ORDER BY r.ordinal),
                        e.key_id, e.sender_id, e.domain_id, e.sender_address, e.domain_name, e.tenant_version,
                        e.sender_version, e.domain_version, e.group_id, e.group_version, e.idempotency_key,
                        e.fingerprint, e.recipients, e.subject, e.text_body, e.html_body, e.to_count, e.cc_count,
                        e.reply_to, e.from_display_name
                    FROM __SCHEMA__.email_outbox_deliveries d
                    JOIN __SCHEMA__.email_outbox e ON e.tenant_id = d.tenant_id AND e.id = d.message_id
                    WHERE d.tenant_id = target.tenant AND d.message_id = target.message AND d.id = target.unit;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_delivery_claim(integer[]) FROM PUBLIC;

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
                IF NOT __SCHEMA__.rystem_api_key_send_current(item.tenant_id, item.key_id, item.sender_id, item.domain_id,
                        item.sender_address, item.domain_name, item.tenant_version, item.sender_version,
                        item.domain_version, item.group_id, item.group_version) THEN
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
                IF NOT __SCHEMA__.rystem_api_key_send_current(item.tenant_id, item.key_id, item.sender_id, item.domain_id,
                        item.sender_address, item.domain_name, item.tenant_version, item.sender_version,
                        item.domain_version, item.group_id, item.group_version) THEN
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

        -- tenant, message, unit, lease, ordinals, states, reply codes, enhanced statuses, reason, retry seconds.
        -- states: 1 accepted, 2 deferred, 3 rejected, 5 failed, 6 uncertain (RecipientState). One for every
        -- recipient still waiting. Before the handoff nothing can be accepted or uncertain.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_complete(uuid, uuid, uuid, uuid, integer[], integer[],
            integer[], text[], text, double precision) RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE item __SCHEMA__.email_outbox%ROWTYPE; unit __SCHEMA__.email_outbox_deliveries%ROWTYPE; refused record;
            BEGIN
                IF $5 IS NULL OR $6 IS NULL OR $7 IS NULL OR $8 IS NULL OR $10 IS NULL OR NOT $10 >= 0
                    OR cardinality($5) NOT BETWEEN 1 AND 20 OR cardinality($6) <> cardinality($5)
                    OR cardinality($7) <> cardinality($5) OR cardinality($8) <> cardinality($5)
                    OR ($9 IS NOT NULL AND $9 !~ '^[a-z_]{1,64}$') THEN RETURN false; END IF;
                -- Feedback suppression below needs the same tenant lock as every other writer.
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 FOR UPDATE;
                IF NOT FOUND THEN RETURN false; END IF;
                SELECT * INTO item FROM __SCHEMA__.email_outbox e WHERE e.tenant_id = $1 AND e.id = $2 FOR UPDATE;
                IF NOT FOUND THEN RETURN false; END IF;
                SELECT * INTO unit FROM __SCHEMA__.email_outbox_deliveries d WHERE d.tenant_id = $1 AND d.message_id = $2
                    AND d.id = $3 AND d.lease_id = $4 AND d.state IN ('leased', 'handing_off') FOR UPDATE;
                IF NOT FOUND OR unit.lease_until <= clock_timestamp() THEN RETURN false; END IF;
                IF ARRAY(SELECT v.ordinal FROM unnest($5) AS v(ordinal) ORDER BY v.ordinal)
                        IS DISTINCT FROM ARRAY(SELECT r.ordinal FROM __SCHEMA__.email_outbox_recipients r
                            WHERE r.tenant_id = $1 AND r.message_id = $2 AND r.delivery_id = $3
                                AND r.state IN ('pending', 'deferred') ORDER BY r.ordinal)
                    OR EXISTS (SELECT 1 FROM unnest($6) AS v(state) WHERE v.state IS NULL OR NOT v.state = ANY(
                        CASE WHEN unit.state = 'leased' THEN ARRAY[2, 3, 5] ELSE ARRAY[1, 2, 3, 5, 6] END))
                    THEN RETURN false; END IF;
                UPDATE __SCHEMA__.email_outbox_recipients r SET
                        state = CASE v.state WHEN 1 THEN 'accepted' WHEN 2 THEN 'deferred' WHEN 3 THEN 'rejected'
                            WHEN 5 THEN 'failed' ELSE 'uncertain' END,
                        reply_code = CASE WHEN v.code BETWEEN 200 AND 599 THEN v.code END,
                        enhanced_status = CASE WHEN v.enhanced ~ '^[245]\.[0-9]{1,3}\.[0-9]{1,3}$' THEN v.enhanced END,
                        updated_at = clock_timestamp()
                    FROM unnest($5, $6, $7, $8) AS v(ordinal, state, code, enhanced)
                    WHERE r.tenant_id = $1 AND r.message_id = $2 AND r.ordinal = v.ordinal;
                -- "No such mailbox" from the next hop suppresses the address.
                FOR refused IN SELECT v.ordinal FROM unnest($5, $6, $8) AS v(ordinal, state, enhanced)
                    WHERE v.state = 3 AND v.enhanced = '5.1.1' ORDER BY v.ordinal
                LOOP
                    PERFORM __SCHEMA__.rystem_suppression_record($1, lower(item.recipients[refused.ordinal] COLLATE "C"), $2);
                END LOOP;
                UPDATE __SCHEMA__.email_outbox_deliveries d SET reason = $9,
                        (reply_code, enhanced_status) = (SELECT r.reply_code, r.enhanced_status
                            FROM __SCHEMA__.email_outbox_recipients r WHERE r.tenant_id = $1 AND r.message_id = $2
                                AND r.delivery_id = $3 AND r.ordinal = ANY($5)
                            ORDER BY r.reply_code IS NULL, r.state = 'accepted', r.ordinal LIMIT 1)
                    WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.id = $3;
                IF 2 = ANY($6) AND unit.expires_at > clock_timestamp() THEN
                    UPDATE __SCHEMA__.email_outbox_deliveries d SET state = 'pending',
                            next_attempt_at = least(clock_timestamp() + make_interval(secs => least($10, 86400)), d.expires_at),
                            lease_id = NULL, lease_until = NULL
                        WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.id = $3;
                ELSE
                    IF 2 = ANY($6) THEN
                        UPDATE __SCHEMA__.email_outbox_recipients r SET state = 'expired', updated_at = clock_timestamp()
                            WHERE r.tenant_id = $1 AND r.message_id = $2 AND r.delivery_id = $3 AND r.state = 'deferred';
                        UPDATE __SCHEMA__.email_outbox_deliveries d SET reason = 'expired'
                            WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.id = $3;
                    END IF;
                    PERFORM __SCHEMA__.rystem_delivery_settle($1, $2, $3);
                END IF;
                PERFORM __SCHEMA__.rystem_delivery_refresh($1, $2);
                RETURN true;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_delivery_complete(uuid, uuid, uuid, uuid, integer[], integer[], integer[], text[], text, double precision) FROM PUBLIC;

        -- tenant, message, unit, lease, delay seconds. Gives a unit back before its handoff, without counting it.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_release(uuid, uuid, uuid, uuid, double precision)
            RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF $5 IS NULL OR NOT $5 >= 0 THEN RETURN false; END IF;
                PERFORM 1 FROM __SCHEMA__.email_outbox e WHERE e.tenant_id = $1 AND e.id = $2 FOR UPDATE;
                IF NOT FOUND THEN RETURN false; END IF;
                UPDATE __SCHEMA__.email_outbox_deliveries d SET state = 'pending', attempts = greatest(d.attempts - 1, 0),
                        next_attempt_at = clock_timestamp() + make_interval(secs => least($5, 3600)),
                        lease_id = NULL, lease_until = NULL
                    WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.id = $3 AND d.lease_id = $4 AND d.state = 'leased'
                        AND d.lease_until > clock_timestamp();
                IF NOT FOUND THEN RETURN false; END IF;
                PERFORM __SCHEMA__.rystem_delivery_refresh($1, $2);
                RETURN true;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_delivery_release(uuid, uuid, uuid, uuid, double precision) FROM PUBLIC;

        -- Same signature as schema 41, so the enqueue grant is kept. Adds the transport check and the units.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_outbox_enqueue(
            uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[])
        RETURNS TABLE (status integer,message_id uuid)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE prior __SCHEMA__.email_outbox%ROWTYPE; admission integer; new_id uuid; unit_id uuid;
            selected smallint; window_hours integer;
        BEGIN
            -- The application validates full canonical mailbox, Unicode and fingerprint semantics.
            IF $12 IS NULL OR length($12)>128 OR $12 COLLATE "C" !~ '^[A-Za-z0-9._-]{1,128}$'
                OR $13 IS NULL OR octet_length($13)<>32 OR $14 IS NULL
                OR cardinality($14) NOT BETWEEN 1 AND 20 OR array_ndims($14) IS DISTINCT FROM 1
                OR $15 IS NULL OR octet_length($15) NOT BETWEEN 1 AND 200
                OR ($16 IS NOT NULL AND octet_length($16) NOT BETWEEN 1 AND 32768)
                OR ($17 IS NOT NULL AND octet_length($17) NOT BETWEEN 1 AND 32768)
                OR ($16 IS NULL AND $17 IS NULL)
                OR $18 IS NULL OR $18 NOT IN (1,2,3)
                OR ($18=1 AND $17 IS NOT NULL) OR ($18=2 AND $17 IS NULL)
                OR ($18<3 AND ($19 IS NOT NULL OR $20 IS NOT NULL OR $21 IS NOT NULL))
                OR ($18=3 AND ($19 IS NULL OR $20 IS NULL OR $19 NOT BETWEEN 1 AND 20 OR $20 NOT BETWEEN 0 AND 20
                    OR $19+$20>cardinality($14)
                    -- v3 needs at least one Cc, Bcc or Reply-To address.
                    OR ($19=cardinality($14) AND $21 IS NULL)))
                OR ($21 IS NOT NULL AND (cardinality($21) NOT BETWEEN 1 AND 5 OR array_ndims($21) IS DISTINCT FROM 1))
                OR $15 ~ '[[:cntrl:]]'
                OR COALESCE(strpos($16,chr(13)),0)>0 OR COALESCE(strpos($17,chr(13)),0)>0
                THEN RETURN QUERY SELECT 0,NULL::uuid; RETURN; END IF;
            IF EXISTS (SELECT 1 FROM unnest($14||COALESCE($21,ARRAY[]::text[])) AS v(address)
                    WHERE address IS NULL OR octet_length(address) NOT BETWEEN 3 AND 254 OR address ~ '[[:space:][:cntrl:]]')
                OR (SELECT count(DISTINCT address COLLATE "C") FROM unnest($14) AS v(address))<>cardinality($14)
                OR (SELECT count(DISTINCT address COLLATE "C") FROM unnest($21) AS v(address))<>COALESCE(cardinality($21),0)
                THEN RETURN QUERY SELECT 0,NULL::uuid; RETURN; END IF;

            PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id=$1 AND t.active FOR UPDATE;
            IF NOT FOUND OR NOT __SCHEMA__.rystem_api_key_send_current($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)
                THEN RETURN QUERY SELECT 0,NULL::uuid; RETURN; END IF;
            SELECT * INTO prior FROM __SCHEMA__.email_outbox e
                WHERE e.tenant_id=$1 AND e.key_id=$2 AND e.idempotency_key=$12 COLLATE "C";
            IF FOUND THEN
                IF prior.fingerprint=$13 AND prior.fingerprint_version=$18 AND prior.sender_id=$3 AND prior.domain_id=$4
                    AND prior.sender_address=$5 COLLATE "C" AND prior.domain_name=$6 COLLATE "C"
                    AND (prior.payload_purged_at IS NOT NULL OR
                        (prior.recipients=$14 COLLATE "C" AND prior.subject=$15 COLLATE "C"
                            AND prior.text_body COLLATE "C" IS NOT DISTINCT FROM $16 COLLATE "C"
                            AND prior.html_body COLLATE "C" IS NOT DISTINCT FROM $17 COLLATE "C"
                            AND prior.to_count IS NOT DISTINCT FROM $19
                            AND prior.cc_count IS NOT DISTINCT FROM $20
                            AND prior.reply_to IS NOT DISTINCT FROM $21 COLLATE "C"))
                    THEN RETURN QUERY SELECT 2,prior.id;
                    ELSE RETURN QUERY SELECT 3,NULL::uuid;
                END IF;
                RETURN;
            END IF;
            -- The kind is chosen at acceptance (002-FR-001); the same rule as TransportRules.Evaluate.
            SELECT c.selected_kind, c.retry_window_hours INTO selected, window_hours
                FROM __SCHEMA__.email_transport_configurations c
                LEFT JOIN __SCHEMA__.email_transport_policies p ON p.tenant_id=c.tenant_id
                WHERE c.tenant_id=$1 AND (c.selected_kind=1 AND COALESCE(p.allow_platform_relay,true)
                    OR c.selected_kind=2 AND COALESCE(p.allow_tenant_relay,true) AND c.relay_secret IS NOT NULL);
            IF NOT FOUND THEN RETURN QUERY SELECT 7,NULL::uuid; RETURN; END IF;
            IF EXISTS (SELECT 1 FROM __SCHEMA__.email_bounce_holds h WHERE h.tenant_id=$1)
                THEN RETURN QUERY SELECT 5,NULL::uuid; RETURN; END IF;
            IF EXISTS (SELECT 1 FROM __SCHEMA__.email_recipient_suppressions s
                WHERE s.tenant_id=$1 AND s.address=ANY(ARRAY(SELECT lower(v.address COLLATE "C") FROM unnest($14) AS v(address))))
                THEN RETURN QUERY SELECT 6,NULL::uuid; RETURN; END IF;
            -- Capacity bounds unfinished work; finished rows are bounded by retention.
            IF (SELECT count(*) FROM __SCHEMA__.email_outbox e
                    WHERE e.tenant_id=$1 AND e.state IN ('pending','leased','handing_off'))>=10000
                THEN RETURN QUERY SELECT 5,NULL::uuid; RETURN; END IF;
            admission := __SCHEMA__.rystem_api_key_send_reserve($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11);
            IF admission<>1 THEN
                RETURN QUERY SELECT CASE WHEN admission=2 THEN 4 ELSE 0 END,NULL::uuid;
                RETURN;
            END IF;
            -- Any insert error aborts the same transaction, including quota mutations.
            new_id := gen_random_uuid();
            unit_id := gen_random_uuid();
            INSERT INTO __SCHEMA__.email_outbox(tenant_id,id,key_id,sender_id,domain_id,sender_address,domain_name,
                tenant_version,sender_version,domain_version,group_id,group_version,idempotency_key,fingerprint,
                fingerprint_version,recipients,subject,text_body,html_body,to_count,cc_count,reply_to,from_display_name)
                VALUES ($1,new_id,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$18,$14,$15,$16,$17,$19,$20,$21,
                    -- The name in force at acceptance; a later rename does not change this message.
                    (SELECT s.display_name FROM __SCHEMA__.email_senders s WHERE s.tenant_id=$1 AND s.id=$3));
            INSERT INTO __SCHEMA__.email_outbox_deliveries(tenant_id,message_id,id,kind,expires_at)
                VALUES ($1,new_id,unit_id,selected,clock_timestamp()+make_interval(hours=>window_hours));
            INSERT INTO __SCHEMA__.email_outbox_recipients(tenant_id,message_id,ordinal,delivery_id)
                SELECT $1,new_id,g.ordinal,unit_id FROM generate_subscripts($14,1) AS g(ordinal);
            RETURN QUERY SELECT 1,new_id;
        END
        $function$;

        -- A report is accepted only for recipients that were handed to the next hop.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_bounce_record(uuid,uuid,text,integer)
        RETURNS integer LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE item __SCHEMA__.email_outbox%ROWTYPE; position integer; previous integer;
        BEGIN
            IF $1 IS NULL OR $2 IS NULL OR $3 IS NULL OR octet_length($3) NOT BETWEEN 3 AND 254
                OR $4 IS NULL OR $4 NOT IN (1,2) THEN RETURN 0; END IF;
            -- Feedback remains valid after key revocation or tenant suspension.
            PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id=$1 FOR UPDATE;
            IF NOT FOUND THEN RETURN 0; END IF;
            SELECT * INTO item FROM __SCHEMA__.email_outbox e WHERE e.tenant_id=$1 AND e.id=$2 FOR UPDATE;
            IF NOT FOUND THEN RETURN 0; END IF;
            SELECT v.ordinality::integer INTO position FROM unnest(item.recipients) WITH ORDINALITY AS v(address,ordinality)
                WHERE v.address COLLATE "C"=$3 COLLATE "C";
            IF NOT FOUND THEN RETURN 0; END IF;
            PERFORM 1 FROM __SCHEMA__.email_outbox_recipients r WHERE r.tenant_id=$1 AND r.message_id=$2
                AND r.ordinal=position AND r.state IN ('accepted','uncertain');
            IF NOT FOUND THEN RETURN 0; END IF;
            SELECT b.kind INTO previous FROM __SCHEMA__.email_recipient_bounces b
                WHERE b.tenant_id=$1 AND b.message_id=$2 AND b.recipient_index=position;
            IF FOUND AND previous >= $4 THEN RETURN 2; END IF;
            INSERT INTO __SCHEMA__.email_recipient_bounces(tenant_id,message_id,recipient_index,kind)
                VALUES ($1,$2,position,$4) ON CONFLICT (tenant_id,message_id,recipient_index)
                DO UPDATE SET kind=EXCLUDED.kind,recorded_at=clock_timestamp();
            IF $4=2 AND __SCHEMA__.rystem_suppression_record($1,lower($3 COLLATE "C"),$2)=3 THEN RETURN 3; END IF;
            RETURN 1;
        END
        $function$;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_feedback_resolve(uuid)
        RETURNS TABLE(tenant_id uuid,message_id uuid,recipients text[])
        LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
            SELECT e.tenant_id,e.id,handed.addresses
            FROM __SCHEMA__.email_outbox_deliveries d
            JOIN __SCHEMA__.email_outbox e ON e.tenant_id=d.tenant_id AND e.id=d.message_id
            CROSS JOIN LATERAL (SELECT ARRAY(SELECT e.recipients[r.ordinal] FROM __SCHEMA__.email_outbox_recipients r
                WHERE r.tenant_id=d.tenant_id AND r.message_id=d.message_id AND r.delivery_id=d.id
                    AND r.state IN ('accepted','uncertain') ORDER BY r.ordinal) AS addresses) handed
            WHERE d.return_path_token=$1 AND e.payload_purged_at IS NULL AND e.recipients IS NOT NULL
                AND cardinality(handed.addresses)>0
                AND COALESCE(e.completed_at,d.completed_at,clock_timestamp())>clock_timestamp()-interval '720 hours';
        $function$;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_outbox_retention()
        RETURNS TABLE (purged integer,deleted integer)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE cutoff timestamptz:=clock_timestamp(); target_tenant uuid; item record;
            scrubbed integer:=0; removed integer:=0;
        BEGIN
            -- One tenant per transaction, tenant-first to serialize with enqueue and feedback.
            SELECT t.id INTO target_tenant FROM __SCHEMA__.tenants t
                WHERE EXISTS (SELECT 1 FROM __SCHEMA__.email_outbox e WHERE e.tenant_id=t.id
                    AND e.state IN ('sent','failed','uncertain')
                    AND (e.completed_at<=cutoff-interval '2160 hours'
                        OR (e.payload_purged_at IS NULL AND e.completed_at<=cutoff-interval '720 hours')))
                ORDER BY t.id LIMIT 1 FOR UPDATE SKIP LOCKED;
            IF NOT FOUND THEN RETURN QUERY SELECT 0,0; RETURN; END IF;
            FOR item IN SELECT e.id,e.completed_at FROM __SCHEMA__.email_outbox e
                WHERE e.tenant_id=target_tenant AND e.state IN ('sent','failed','uncertain')
                    AND (e.completed_at<=cutoff-interval '2160 hours'
                        OR (e.payload_purged_at IS NULL AND e.completed_at<=cutoff-interval '720 hours'))
                ORDER BY e.completed_at,e.id LIMIT 100 FOR UPDATE SKIP LOCKED
            LOOP
                IF item.completed_at<=cutoff-interval '2160 hours' THEN
                    DELETE FROM __SCHEMA__.email_outbox e WHERE e.tenant_id=target_tenant AND e.id=item.id;
                    removed:=removed+1;
                ELSE
                    UPDATE __SCHEMA__.email_outbox e
                        SET recipients=NULL,reply_to=NULL,subject=NULL,text_body=NULL,html_body=NULL,from_display_name=NULL,payload_purged_at=cutoff
                        WHERE e.tenant_id=target_tenant AND e.id=item.id;
                    UPDATE __SCHEMA__.email_outbox_deliveries d SET return_path_token=NULL
                        WHERE d.tenant_id=target_tenant AND d.message_id=item.id;
                    scrubbed:=scrubbed+1;
                END IF;
            END LOOP;
            RETURN QUERY SELECT scrubbed,removed;
        END
        $function$;
        """;
}
