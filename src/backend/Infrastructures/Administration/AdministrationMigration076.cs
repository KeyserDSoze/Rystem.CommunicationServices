namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration076
{
    internal const string Sql = """
        -- Signed webhooks (003-US-02, US-03; ADR 0281): endpoints of an organization, one delivery for each endpoint
        -- an event goes to, and what each attempt got back. No foreign keys, so that nothing here takes a lock the
        -- functions that record events, which already hold their message, could deadlock on.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_webhook_endpoints (
            tenant_id uuid NOT NULL,
            id uuid NOT NULL,
            url text NOT NULL CHECK (length(url) <= 2048 AND starts_with(url, 'https://')),
            -- Null: every type.
            types text[] CHECK (cardinality(types) BETWEEN 1 AND 8 AND types <@ ARRAY['email.accepted','email.relayed',
                'email.delivered','email.deferred','email.bounced','email.failed','email.uncertain','email.complained']),
            include_recipient boolean NOT NULL DEFAULT false,
            state text NOT NULL DEFAULT 'pending' CHECK (state IN ('pending','active','disabled')),
            disabled_reason text CHECK (disabled_reason IN ('administrator','gone','failing')),
            version bigint NOT NULL DEFAULT 1,
            -- Secrets are encrypted by the application; this database holds no key that reads them.
            secret_id uuid NOT NULL,
            secret_key_id text NOT NULL,
            secret_envelope bytea NOT NULL CHECK (octet_length(secret_envelope) BETWEEN 1 AND 200),
            previous_secret_id uuid,
            previous_secret_key_id text,
            previous_secret_envelope bytea CHECK (octet_length(previous_secret_envelope) BETWEEN 1 AND 200),
            previous_expires_at timestamptz,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            failing_since timestamptz,
            last_success_at timestamptz,
            last_failure_at timestamptz,
            last_failure text,
            last_status integer,
            PRIMARY KEY (tenant_id, id),
            CHECK ((state = 'disabled') = (disabled_reason IS NOT NULL)),
            CHECK (num_nulls(previous_secret_id, previous_secret_key_id, previous_secret_envelope, previous_expires_at)
                IN (0, 4))
        );
        -- What an organization has asked of its webhooks lately, apart from them so that a new one starts nothing over.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_webhook_limits (
            tenant_id uuid PRIMARY KEY,
            -- Tests, redeliveries and replays asked for in the current minute.
            actions_since timestamptz NOT NULL,
            actions integer NOT NULL,
            -- Deliveries queued by replays in the 24 hours from replay_since.
            replay_since timestamptz,
            replayed integer NOT NULL DEFAULT 0
        );
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_webhook_deliveries (
            tenant_id uuid NOT NULL,
            id uuid NOT NULL DEFAULT gen_random_uuid(),
            endpoint_id uuid NOT NULL,
            event_id uuid NOT NULL,
            event_type text NOT NULL,
            occurred_at timestamptz NOT NULL,
            include_recipient boolean NOT NULL DEFAULT false,
            state text NOT NULL DEFAULT 'pending'
                CHECK (state IN ('pending','in_progress','succeeded','failed','cancelled')),
            attempts integer NOT NULL DEFAULT 0 CHECK (attempts BETWEEN 0 AND 10),
            next_attempt_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            lease_token uuid,
            lease_until timestamptz,
            replay_id uuid,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            completed_at timestamptz,
            PRIMARY KEY (tenant_id, id),
            CHECK ((state = 'in_progress') = (lease_token IS NOT NULL AND lease_until IS NOT NULL))
        );
        CREATE INDEX IF NOT EXISTS email_webhook_deliveries_open ON __SCHEMA__.email_webhook_deliveries
            (tenant_id, endpoint_id, (replay_id IS NOT NULL), next_attempt_at) WHERE state IN ('pending','in_progress');
        -- What a claim and the backlog count look for, a range for each webhook, so that what waits costs them nothing:
        -- new events, replayed ones and tests apart.
        CREATE INDEX IF NOT EXISTS email_webhook_deliveries_live ON __SCHEMA__.email_webhook_deliveries
            (tenant_id, endpoint_id, next_attempt_at) WHERE state = 'pending' AND replay_id IS NULL;
        CREATE INDEX IF NOT EXISTS email_webhook_deliveries_replayed ON __SCHEMA__.email_webhook_deliveries
            (tenant_id, endpoint_id, next_attempt_at) WHERE state = 'pending' AND replay_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS email_webhook_deliveries_tests ON __SCHEMA__.email_webhook_deliveries
            (tenant_id, endpoint_id, next_attempt_at)
            WHERE state IN ('pending','in_progress') AND event_type = 'webhook.test';
        CREATE INDEX IF NOT EXISTS email_webhook_deliveries_leased ON __SCHEMA__.email_webhook_deliveries
            (lease_until) WHERE state = 'in_progress';
        CREATE INDEX IF NOT EXISTS email_webhook_deliveries_list ON __SCHEMA__.email_webhook_deliveries
            (tenant_id, endpoint_id, created_at DESC, id DESC);
        CREATE INDEX IF NOT EXISTS email_webhook_deliveries_age ON __SCHEMA__.email_webhook_deliveries (created_at);
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_webhook_attempts (
            tenant_id uuid NOT NULL,
            delivery_id uuid NOT NULL,
            number integer NOT NULL CHECK (number BETWEEN 1 AND 10),
            attempted_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            status_code integer CHECK (status_code BETWEEN 100 AND 999),
            duration_ms integer NOT NULL CHECK (duration_ms >= 0),
            failure text CHECK (failure IN ('url','dns','address','connect','tls','timeout','response','status')),
            PRIMARY KEY (tenant_id, delivery_id, number)
        );
        -- Deliveries are built from the event, and a replay reads a window of an organization's events.
        CREATE INDEX IF NOT EXISTS email_events_id ON __SCHEMA__.email_events (tenant_id, id);
        CREATE INDEX IF NOT EXISTS email_events_time ON __SCHEMA__.email_events (tenant_id, occurred_at);

        REVOKE ALL ON __SCHEMA__.email_webhook_endpoints, __SCHEMA__.email_webhook_deliveries,
            __SCHEMA__.email_webhook_attempts, __SCHEMA__.email_webhook_limits FROM PUBLIC;
        ALTER TABLE __SCHEMA__.email_webhook_endpoints ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.email_webhook_endpoints;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_webhook_endpoints
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        ALTER TABLE __SCHEMA__.email_webhook_deliveries ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.email_webhook_deliveries;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_webhook_deliveries
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        ALTER TABLE __SCHEMA__.email_webhook_attempts ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.email_webhook_attempts;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_webhook_attempts
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);

        ALTER TABLE __SCHEMA__.email_webhook_limits ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.email_webhook_limits;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_webhook_limits
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);

        -- An endpoint that keeps failing is disabled by the platform, with no person to name.
        ALTER TABLE __SCHEMA__.organization_audit ALTER COLUMN actor_tenant_id DROP NOT NULL,
            ALTER COLUMN actor_administrator_id DROP NOT NULL;
        ALTER TABLE __SCHEMA__.organization_audit ADD COLUMN IF NOT EXISTS webhook_id uuid;
        ALTER TABLE __SCHEMA__.organization_audit DROP CONSTRAINT IF EXISTS organization_audit_action_check,
            ADD CONSTRAINT organization_audit_action_check CHECK (action IN ('organization.created',
                'organization.renamed', 'organization.suspended', 'organization.reactivated', 'service.created',
                'service.renamed', 'service.archived', 'service.restored', 'webhook.created', 'webhook.updated',
                'webhook.enabled', 'webhook.disabled', 'webhook.deleted', 'webhook.tested', 'webhook.secret_rotated',
                'webhook.redelivered', 'webhook.replayed', 'webhook.disabled_automatically'));
        ALTER TABLE __SCHEMA__.organization_audit DROP CONSTRAINT IF EXISTS organization_audit_actor_check,
            ADD CONSTRAINT organization_audit_actor_check CHECK ((actor_tenant_id IS NULL) = (actor_administrator_id IS NULL)
                AND (actor_tenant_id IS NOT NULL OR action = 'webhook.disabled_automatically'));

        -- As schema 68, with one delivery for each active endpoint that asked for the type (at most five). No
        -- endpoint row is locked and no constraint can refuse the insert, so nothing about webhooks fails or delays
        -- the producer (003-FR-002).
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_event_append(uuid, text, uuid, integer, smallint, integer,
            smallint, text, text, text) RETURNS void
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE number integer; recorded uuid; happened timestamptz;
            BEGIN
                INSERT INTO __SCHEMA__.email_event_sequences AS s (tenant_id, message_id, last_sequence) VALUES ($1, $3, 0)
                    ON CONFLICT (tenant_id, message_id) DO UPDATE SET last_sequence = s.last_sequence;
                -- The same change recorded again is nothing new and takes no number.
                IF EXISTS (SELECT 1 FROM __SCHEMA__.email_events e WHERE e.tenant_id = $1 AND e.dedupe_key = $10) THEN
                    RETURN;
                END IF;
                UPDATE __SCHEMA__.email_event_sequences s SET last_sequence = s.last_sequence + 1
                    WHERE s.tenant_id = $1 AND s.message_id = $3 RETURNING s.last_sequence INTO number;
                INSERT INTO __SCHEMA__.email_events(tenant_id, type, message_id, recipient_index, sequence, transport,
                        attempt, smtp_code, enhanced_status, reason, dedupe_key)
                    VALUES ($1, $2, $3, $4, number, $5, $6, $7, $8, $9, $10)
                    RETURNING id, occurred_at INTO recorded, happened;
                INSERT INTO __SCHEMA__.email_webhook_deliveries(tenant_id, endpoint_id, event_id, event_type, occurred_at,
                        include_recipient)
                    SELECT $1, w.id, recorded, $2, happened, w.include_recipient FROM __SCHEMA__.email_webhook_endpoints w
                    WHERE w.tenant_id = $1 AND w.state = 'active' AND (w.types IS NULL OR $2 = ANY (w.types));
            END
            $function$;

        -- organization, actor or null, action, endpoint.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_webhook_audit(uuid, uuid, text, uuid) RETURNS void
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            INSERT INTO __SCHEMA__.organization_audit(id, tenant_id, actor_tenant_id, actor_administrator_id, action,
                    webhook_id)
                VALUES (gen_random_uuid(), $1, CASE WHEN $2 IS NULL THEN NULL ELSE $1 END, $2, $3, $4)
            $function$;

        -- Deliveries not finished end without being sent; with $3, only the tests. What a replay queued is removed, so
        -- that replaying and disabling over and over keeps nothing.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_webhook_cancel(uuid, uuid, boolean) RETURNS void
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            WITH dropped AS (DELETE FROM __SCHEMA__.email_webhook_deliveries d
                    WHERE d.tenant_id = $1 AND d.endpoint_id = $2 AND d.state IN ('pending','in_progress')
                        AND d.replay_id IS NOT NULL AND NOT $3
                    RETURNING d.id)
            DELETE FROM __SCHEMA__.email_webhook_attempts a USING dropped x WHERE a.tenant_id = $1 AND a.delivery_id = x.id;
            UPDATE __SCHEMA__.email_webhook_deliveries d SET state = 'cancelled', completed_at = clock_timestamp(),
                    lease_token = NULL, lease_until = NULL
                WHERE d.tenant_id = $1 AND d.endpoint_id = $2 AND d.state IN ('pending','in_progress')
                    AND (NOT $3 OR d.event_type = 'webhook.test')
            $function$;

        -- Ten tests, redeliveries and replays a minute for each organization. Its row is held until the transaction
        -- ends, so that what is left of a quota is taken once.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_webhook_action(uuid) RETURNS boolean
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            INSERT INTO __SCHEMA__.email_webhook_limits AS l (tenant_id, actions_since, actions)
                VALUES ($1, clock_timestamp(), 1)
                ON CONFLICT (tenant_id) DO UPDATE SET
                    actions_since = CASE WHEN l.actions_since <= clock_timestamp() - interval '1 minute'
                        THEN clock_timestamp() ELSE l.actions_since END,
                    actions = CASE WHEN l.actions_since <= clock_timestamp() - interval '1 minute'
                        THEN 1 ELSE least(l.actions + 1, 11) END
                RETURNING l.actions <= 10
            $function$;

        -- organization, actor, credential version. No secret is returned.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_webhook_list(uuid, uuid, bigint)
            RETURNS TABLE (id uuid, url text, types text[], include_recipient boolean, state text, disabled_reason text,
                version bigint, created_at timestamptz, updated_at timestamptz, failing_since timestamptz,
                last_success_at timestamptz, last_failure_at timestamptz, last_failure text, last_status integer,
                previous_secret_expires_at timestamptz, waiting bigint, testing boolean)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT w.id, w.url, w.types, w.include_recipient, w.state, w.disabled_reason, w.version, w.created_at,
                w.updated_at, w.failing_since, w.last_success_at, w.last_failure_at, w.last_failure, w.last_status,
                CASE WHEN w.previous_expires_at > clock_timestamp() THEN w.previous_expires_at END,
                (SELECT count(*) FROM (SELECT 1 FROM __SCHEMA__.email_webhook_deliveries d WHERE d.tenant_id = w.tenant_id
                    AND d.endpoint_id = w.id AND d.state IN ('pending','in_progress') LIMIT 10001) open),
                EXISTS (SELECT 1 FROM __SCHEMA__.email_webhook_deliveries d WHERE d.tenant_id = w.tenant_id
                    AND d.endpoint_id = w.id AND d.state IN ('pending','in_progress') AND d.event_type = 'webhook.test')
            FROM __SCHEMA__.email_webhook_endpoints w
            WHERE w.tenant_id = $1 AND __SCHEMA__.rystem_transport_admin($1, $2, $3)
            ORDER BY w.created_at, w.id
            $function$;

        -- organization, actor, version, endpoint, url, types, include recipient, secret id, key id, envelope.
        -- 0 done, 1 forbidden, 4 limit, 5 invalid.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_webhook_create(uuid, uuid, bigint, uuid, text, text[], boolean, uuid,
            text, bytea) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF NOT __SCHEMA__.rystem_transport_admin($1, $2, $3) THEN RETURN 1; END IF;
                IF num_nulls($4, $5, $7, $8, $9, $10) > 0 THEN RETURN 5; END IF;
                PERFORM pg_advisory_xact_lock(hashtextextended('rystem.webhook:' || $1::text, 0));
                IF (SELECT count(*) FROM __SCHEMA__.email_webhook_endpoints w WHERE w.tenant_id = $1) >= 5 THEN
                    RETURN 4;
                END IF;
                INSERT INTO __SCHEMA__.email_webhook_endpoints(tenant_id, id, url, types, include_recipient, secret_id,
                        secret_key_id, secret_envelope)
                    VALUES ($1, $4, $5, $6, $7, $8, $9, $10);
                PERFORM __SCHEMA__.rystem_webhook_audit($1, $2, 'webhook.created', $4);
                RETURN 0;
            END
            $function$;

        -- organization, actor, version, endpoint, url, types, include recipient, expected version.
        -- 0, 1 forbidden, 2 conflict, 5 invalid, 7 not found.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_webhook_update(uuid, uuid, bigint, uuid, text, text[], boolean, bigint)
            RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE kept __SCHEMA__.email_webhook_endpoints%ROWTYPE;
            BEGIN
                IF NOT __SCHEMA__.rystem_transport_admin($1, $2, $3) THEN RETURN 1; END IF;
                IF num_nulls($4, $5, $7, $8) > 0 THEN RETURN 5; END IF;
                SELECT w.* INTO kept FROM __SCHEMA__.email_webhook_endpoints w WHERE w.tenant_id = $1 AND w.id = $4 FOR UPDATE;
                IF NOT FOUND THEN RETURN 7; END IF;
                IF kept.version <> $8 THEN RETURN 2; END IF;
                IF $5 IS DISTINCT FROM kept.url THEN
                    -- A new address has to answer a test of its own; what the old one answered says nothing about it.
                    PERFORM __SCHEMA__.rystem_webhook_cancel($1, $4, true);
                    UPDATE __SCHEMA__.email_webhook_endpoints w SET url = $5,
                            state = CASE WHEN w.state = 'disabled' THEN 'disabled' ELSE 'pending' END, failing_since = NULL,
                            last_success_at = NULL, last_failure_at = NULL, last_failure = NULL, last_status = NULL
                        WHERE w.tenant_id = $1 AND w.id = $4;
                END IF;
                UPDATE __SCHEMA__.email_webhook_endpoints w SET types = $6, include_recipient = $7, version = w.version + 1,
                        updated_at = clock_timestamp()
                    WHERE w.tenant_id = $1 AND w.id = $4;
                PERFORM __SCHEMA__.rystem_webhook_audit($1, $2, 'webhook.updated', $4);
                RETURN 0;
            END
            $function$;

        -- organization, actor, version, endpoint, enabled, expected version. 0, 1, 2, 7.
        -- Enabling returns the endpoint to pending: a test activates it again.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_webhook_set_enabled(uuid, uuid, bigint, uuid, boolean, bigint)
            RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE kept __SCHEMA__.email_webhook_endpoints%ROWTYPE;
            BEGIN
                IF NOT __SCHEMA__.rystem_transport_admin($1, $2, $3) THEN RETURN 1; END IF;
                SELECT w.* INTO kept FROM __SCHEMA__.email_webhook_endpoints w WHERE w.tenant_id = $1 AND w.id = $4 FOR UPDATE;
                IF NOT FOUND THEN RETURN 7; END IF;
                IF kept.version IS DISTINCT FROM $6 THEN RETURN 2; END IF;
                IF $5 AND kept.state = 'disabled' THEN
                    UPDATE __SCHEMA__.email_webhook_endpoints w SET state = 'pending', disabled_reason = NULL,
                            failing_since = NULL, version = w.version + 1, updated_at = clock_timestamp()
                        WHERE w.tenant_id = $1 AND w.id = $4;
                    PERFORM __SCHEMA__.rystem_webhook_audit($1, $2, 'webhook.enabled', $4);
                ELSIF NOT $5 AND kept.state <> 'disabled' THEN
                    PERFORM __SCHEMA__.rystem_webhook_cancel($1, $4, false);
                    UPDATE __SCHEMA__.email_webhook_endpoints w SET state = 'disabled', disabled_reason = 'administrator',
                            version = w.version + 1, updated_at = clock_timestamp()
                        WHERE w.tenant_id = $1 AND w.id = $4;
                    PERFORM __SCHEMA__.rystem_webhook_audit($1, $2, 'webhook.disabled', $4);
                END IF;
                RETURN 0;
            END
            $function$;

        -- organization, actor, version, endpoint, expected version. 0, 1, 2, 7.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_webhook_delete(uuid, uuid, bigint, uuid, bigint) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE kept_version bigint;
            BEGIN
                IF NOT __SCHEMA__.rystem_transport_admin($1, $2, $3) THEN RETURN 1; END IF;
                SELECT w.version INTO kept_version FROM __SCHEMA__.email_webhook_endpoints w
                    WHERE w.tenant_id = $1 AND w.id = $4 FOR UPDATE;
                IF NOT FOUND THEN RETURN 7; END IF;
                IF kept_version IS DISTINCT FROM $5 THEN RETURN 2; END IF;
                DELETE FROM __SCHEMA__.email_webhook_attempts a USING __SCHEMA__.email_webhook_deliveries d
                    WHERE d.tenant_id = $1 AND d.endpoint_id = $4 AND a.tenant_id = d.tenant_id AND a.delivery_id = d.id;
                DELETE FROM __SCHEMA__.email_webhook_deliveries d WHERE d.tenant_id = $1 AND d.endpoint_id = $4;
                DELETE FROM __SCHEMA__.email_webhook_endpoints w WHERE w.tenant_id = $1 AND w.id = $4;
                PERFORM __SCHEMA__.rystem_webhook_audit($1, $2, 'webhook.deleted', $4);
                RETURN 0;
            END
            $function$;

        -- organization, actor, version, endpoint, id of the test event. 0, 1, 7, 8 too many, 9 disabled.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_webhook_test(uuid, uuid, bigint, uuid, uuid) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE kept_state text;
            BEGIN
                IF NOT __SCHEMA__.rystem_transport_admin($1, $2, $3) THEN RETURN 1; END IF;
                SELECT w.state INTO kept_state FROM __SCHEMA__.email_webhook_endpoints w
                    WHERE w.tenant_id = $1 AND w.id = $4 FOR UPDATE;
                IF NOT FOUND THEN RETURN 7; END IF;
                IF kept_state = 'disabled' THEN RETURN 9; END IF;
                IF NOT __SCHEMA__.rystem_webhook_action($1) THEN RETURN 8; END IF;
                -- One test waiting is enough.
                IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_webhook_deliveries d WHERE d.tenant_id = $1
                        AND d.endpoint_id = $4 AND d.state IN ('pending','in_progress') AND d.event_type = 'webhook.test') THEN
                    INSERT INTO __SCHEMA__.email_webhook_deliveries(tenant_id, endpoint_id, event_id, event_type, occurred_at)
                        VALUES ($1, $4, $5, 'webhook.test', clock_timestamp());
                END IF;
                PERFORM __SCHEMA__.rystem_webhook_audit($1, $2, 'webhook.tested', $4);
                RETURN 0;
            END
            $function$;

        -- organization, actor, version, endpoint, secret id, key id, envelope, overlap in hours, expected version.
        -- 0, 1, 2, 5, 7. The replaced secret keeps signing for the overlap; 0 revokes it now.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_webhook_rotate(uuid, uuid, bigint, uuid, uuid, text, bytea, integer,
            bigint) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE kept_version bigint;
            BEGIN
                IF NOT __SCHEMA__.rystem_transport_admin($1, $2, $3) THEN RETURN 1; END IF;
                IF num_nulls($4, $5, $6, $7, $8, $9) > 0 OR $8 NOT BETWEEN 0 AND 168 THEN RETURN 5; END IF;
                SELECT w.version INTO kept_version FROM __SCHEMA__.email_webhook_endpoints w
                    WHERE w.tenant_id = $1 AND w.id = $4 FOR UPDATE;
                IF NOT FOUND THEN RETURN 7; END IF;
                IF kept_version <> $9 THEN RETURN 2; END IF;
                UPDATE __SCHEMA__.email_webhook_endpoints w SET
                        previous_secret_id = CASE WHEN $8 > 0 THEN w.secret_id END,
                        previous_secret_key_id = CASE WHEN $8 > 0 THEN w.secret_key_id END,
                        previous_secret_envelope = CASE WHEN $8 > 0 THEN w.secret_envelope END,
                        previous_expires_at = CASE WHEN $8 > 0 THEN clock_timestamp() + make_interval(hours => $8) END,
                        secret_id = $5, secret_key_id = $6, secret_envelope = $7, version = w.version + 1,
                        updated_at = clock_timestamp()
                    WHERE w.tenant_id = $1 AND w.id = $4;
                PERFORM __SCHEMA__.rystem_webhook_audit($1, $2, 'webhook.secret_rotated', $4);
                RETURN 0;
            END
            $function$;

        -- organization, actor, version, endpoint, state or null, the delivery before which to read or null, limit.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_webhook_deliveries(uuid, uuid, bigint, uuid, text, uuid, integer)
            RETURNS TABLE (id uuid, event_id uuid, event_type text, state text, attempts integer, replayed boolean,
                created_at timestamptz, next_attempt_at timestamptz, completed_at timestamptz, history jsonb)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT d.id, d.event_id, d.event_type, d.state, d.attempts, d.replay_id IS NOT NULL, d.created_at,
                CASE WHEN d.state = 'pending' THEN d.next_attempt_at END, d.completed_at,
                (SELECT COALESCE(jsonb_agg(jsonb_build_object('number', a.number, 'at', a.attempted_at,
                        'statusCode', a.status_code, 'durationMs', a.duration_ms, 'failure', a.failure)
                        ORDER BY a.number), '[]'::jsonb)
                    FROM __SCHEMA__.email_webhook_attempts a WHERE a.tenant_id = d.tenant_id AND a.delivery_id = d.id)
            FROM __SCHEMA__.email_webhook_deliveries d
            WHERE d.tenant_id = $1 AND d.endpoint_id = $4 AND __SCHEMA__.rystem_transport_admin($1, $2, $3)
                AND ($5 IS NULL OR d.state = $5)
                AND ($6 IS NULL OR (d.created_at, d.id) < (SELECT c.created_at, c.id
                    FROM __SCHEMA__.email_webhook_deliveries c WHERE c.tenant_id = $1 AND c.endpoint_id = $4 AND c.id = $6))
            ORDER BY d.created_at DESC, d.id DESC
            LIMIT least(greatest($7, 1), 101)
            $function$;

        -- organization, actor, version, endpoint, delivery. 0 queued again, 1, 5 a test, 7 no such delivery or its
        -- event is gone, 8 too many, 9 endpoint not active, 10 not finished.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_webhook_redeliver(uuid, uuid, bigint, uuid, uuid) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE kept_state text; chosen __SCHEMA__.email_webhook_deliveries%ROWTYPE;
            BEGIN
                IF NOT __SCHEMA__.rystem_transport_admin($1, $2, $3) THEN RETURN 1; END IF;
                SELECT w.state INTO kept_state FROM __SCHEMA__.email_webhook_endpoints w
                    WHERE w.tenant_id = $1 AND w.id = $4 FOR UPDATE;
                IF NOT FOUND THEN RETURN 7; END IF;
                SELECT d.* INTO chosen FROM __SCHEMA__.email_webhook_deliveries d
                    WHERE d.tenant_id = $1 AND d.endpoint_id = $4 AND d.id = $5;
                IF NOT FOUND THEN RETURN 7; END IF;
                IF chosen.event_type = 'webhook.test' THEN RETURN 5; END IF;
                IF kept_state <> 'active' THEN RETURN 9; END IF;
                IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_events e WHERE e.tenant_id = $1 AND e.id = chosen.event_id)
                    THEN RETURN 7; END IF;
                IF EXISTS (SELECT 1 FROM __SCHEMA__.email_webhook_deliveries d WHERE d.tenant_id = $1
                        AND d.endpoint_id = $4 AND d.event_id = chosen.event_id AND d.state IN ('pending','in_progress'))
                    THEN RETURN 10; END IF;
                IF NOT __SCHEMA__.rystem_webhook_action($1) THEN RETURN 8; END IF;
                INSERT INTO __SCHEMA__.email_webhook_deliveries(tenant_id, endpoint_id, event_id, event_type, occurred_at,
                        include_recipient)
                    VALUES ($1, $4, chosen.event_id, chosen.event_type, chosen.occurred_at, chosen.include_recipient);
                PERFORM __SCHEMA__.rystem_webhook_audit($1, $2, 'webhook.redelivered', $4);
                RETURN 0;
            END
            $function$;

        -- organization, actor, version, endpoint, from, to, types or null, replay id. Queues each matching event once,
        -- oldest first, and at most 50,000 in 24 hours for an organization. status: 0, 1, 5 invalid, 7, 8 too many,
        -- 9 not active, 10 one already running, 12 over 10,000, 13 over what is left of the day.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_webhook_replay(uuid, uuid, bigint, uuid, timestamptz, timestamptz,
            text[], uuid) RETURNS TABLE (status integer, queued integer)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE kept __SCHEMA__.email_webhook_endpoints%ROWTYPE; found_events integer; spent integer;
            BEGIN
                IF NOT __SCHEMA__.rystem_transport_admin($1, $2, $3) THEN RETURN QUERY SELECT 1, 0; RETURN; END IF;
                IF num_nulls($4, $5, $6, $8) > 0 OR $5 >= $6 THEN RETURN QUERY SELECT 5, 0; RETURN; END IF;
                SELECT w.* INTO kept FROM __SCHEMA__.email_webhook_endpoints w WHERE w.tenant_id = $1 AND w.id = $4 FOR UPDATE;
                IF NOT FOUND THEN RETURN QUERY SELECT 7, 0; RETURN; END IF;
                IF kept.state <> 'active' THEN RETURN QUERY SELECT 9, 0; RETURN; END IF;
                IF EXISTS (SELECT 1 FROM __SCHEMA__.email_webhook_deliveries d WHERE d.tenant_id = $1 AND d.endpoint_id = $4
                        AND d.state IN ('pending','in_progress') AND d.replay_id IS NOT NULL) THEN
                    RETURN QUERY SELECT 10, 0; RETURN;
                END IF;
                IF NOT __SCHEMA__.rystem_webhook_action($1) THEN RETURN QUERY SELECT 8, 0; RETURN; END IF;
                SELECT count(*) INTO found_events FROM (
                    SELECT 1 FROM __SCHEMA__.email_events e
                    WHERE e.tenant_id = $1 AND e.occurred_at >= $5 AND e.occurred_at < $6
                        AND (kept.types IS NULL OR e.type = ANY (kept.types)) AND ($7 IS NULL OR e.type = ANY ($7))
                    LIMIT 10001) bounded;
                IF found_events > 10000 THEN RETURN QUERY SELECT 12, 0; RETURN; END IF;
                -- What replays queued counts, whatever happened to it since.
                SELECT CASE WHEN l.replay_since > clock_timestamp() - interval '24 hours' THEN l.replayed ELSE 0 END
                    INTO spent FROM __SCHEMA__.email_webhook_limits l WHERE l.tenant_id = $1;
                IF spent + found_events > 50000 THEN RETURN QUERY SELECT 13, 0; RETURN; END IF;
                INSERT INTO __SCHEMA__.email_webhook_deliveries(tenant_id, endpoint_id, event_id, event_type, occurred_at,
                        include_recipient, replay_id)
                    SELECT $1, $4, e.id, e.type, e.occurred_at, kept.include_recipient, $8 FROM __SCHEMA__.email_events e
                    WHERE e.tenant_id = $1 AND e.occurred_at >= $5 AND e.occurred_at < $6
                        AND (kept.types IS NULL OR e.type = ANY (kept.types)) AND ($7 IS NULL OR e.type = ANY ($7))
                        AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_webhook_deliveries d WHERE d.tenant_id = $1
                            AND d.endpoint_id = $4 AND d.event_id = e.id AND d.state IN ('pending','in_progress'))
                    ORDER BY e.occurred_at, e.message_id, e.sequence;
                GET DIAGNOSTICS found_events = ROW_COUNT;
                UPDATE __SCHEMA__.email_webhook_limits l SET
                        replay_since = CASE WHEN spent = 0 THEN clock_timestamp() ELSE l.replay_since END,
                        replayed = spent + found_events
                    WHERE l.tenant_id = $1;
                PERFORM __SCHEMA__.rystem_webhook_audit($1, $2, 'webhook.replayed', $4);
                RETURN QUERY SELECT 0, found_events;
            END
            $function$;

        -- lease in seconds, how many. Takes turns between active organizations, at most four at once to one endpoint,
        -- and new events before replayed ones. A lease that ends without a result is claimed again.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_webhook_claim(integer, integer)
            RETURNS TABLE (tenant_id uuid, delivery_id uuid, lease_token uuid, endpoint_id uuid, url text, attempt integer,
                event_id uuid, event_type text, occurred_at timestamptz, message_id uuid, recipient_index integer,
                sequence integer, transport smallint, event_attempt integer, smtp_code integer, enhanced_status text,
                reason text, recipient text, secret_id uuid, secret_key_id text, secret_envelope bytea,
                previous_secret_id uuid, previous_secret_key_id text, previous_secret_envelope bytea)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            #variable_conflict use_column
            DECLARE instant timestamptz := clock_timestamp(); taken record;
            BEGIN
                IF $1 IS NULL OR $1 NOT BETWEEN 30 AND 600 OR $2 IS NULL OR $2 NOT BETWEEN 1 AND 100 THEN RETURN; END IF;
                -- One claim at a time, so that the bound of an endpoint holds across replicas.
                PERFORM pg_advisory_xact_lock(hashtextextended('rystem.webhook:claim', 0));
                -- A lease that ran out goes back to wait, or ends here with no attempt left.
                UPDATE __SCHEMA__.email_webhook_deliveries d SET
                        state = CASE WHEN d.attempts >= 10 THEN 'failed' ELSE 'pending' END,
                        completed_at = CASE WHEN d.attempts >= 10 THEN instant END, lease_token = NULL, lease_until = NULL
                    WHERE d.state = 'in_progress' AND d.lease_until <= instant;
                FOR taken IN
                    WITH running AS (
                        SELECT d.tenant_id, d.endpoint_id, count(*) AS amount FROM __SCHEMA__.email_webhook_deliveries d
                        WHERE d.state = 'in_progress' AND d.lease_until > instant GROUP BY d.tenant_id, d.endpoint_id),
                    due AS (
                        SELECT q.tenant_id, q.id, q.replayed, q.next_attempt_at,
                            row_number() OVER (PARTITION BY w.tenant_id ORDER BY q.position, q.replayed, q.next_attempt_at)
                                + COALESCE((SELECT sum(x.amount) FROM running x WHERE x.tenant_id = w.tenant_id), 0) AS turn
                        FROM __SCHEMA__.email_webhook_endpoints w
                        -- Nothing is sent for a suspended organization; it waits.
                        JOIN __SCHEMA__.tenants t ON t.id = w.tenant_id AND t.active
                        LEFT JOIN running r ON r.tenant_id = w.tenant_id AND r.endpoint_id = w.id
                        CROSS JOIN LATERAL (
                            SELECT c.tenant_id, c.id, c.replayed, c.next_attempt_at,
                                row_number() OVER (ORDER BY c.replayed, c.next_attempt_at) AS position
                            FROM (
                                (SELECT d.tenant_id, d.id, false AS replayed, d.next_attempt_at
                                    FROM __SCHEMA__.email_webhook_deliveries d
                                    WHERE w.state = 'active' AND d.tenant_id = w.tenant_id AND d.endpoint_id = w.id
                                        AND d.state = 'pending' AND d.replay_id IS NULL AND d.next_attempt_at <= instant
                                    ORDER BY d.next_attempt_at LIMIT 4)
                                UNION ALL
                                (SELECT d.tenant_id, d.id, true, d.next_attempt_at
                                    FROM __SCHEMA__.email_webhook_deliveries d
                                    WHERE w.state = 'active' AND d.tenant_id = w.tenant_id AND d.endpoint_id = w.id
                                        AND d.state = 'pending' AND d.replay_id IS NOT NULL AND d.next_attempt_at <= instant
                                    ORDER BY d.next_attempt_at LIMIT 4)
                                UNION ALL
                                -- A webhook not active yet is sent its test and nothing else.
                                (SELECT d.tenant_id, d.id, false, d.next_attempt_at
                                    FROM __SCHEMA__.email_webhook_deliveries d
                                    WHERE w.state = 'pending' AND d.tenant_id = w.tenant_id AND d.endpoint_id = w.id
                                        AND d.state = 'pending' AND d.event_type = 'webhook.test'
                                        AND d.next_attempt_at <= instant
                                    ORDER BY d.next_attempt_at LIMIT 4)
                            ) c
                            ORDER BY c.replayed, c.next_attempt_at
                            LIMIT greatest(4 - COALESCE(r.amount, 0), 0)) q
                        WHERE w.state <> 'disabled'),
                    picked AS (
                        SELECT due.tenant_id, due.id FROM due ORDER BY due.turn, due.replayed, due.next_attempt_at LIMIT $2),
                    -- A row somebody is changing now is left for the next claim.
                    free AS (
                        SELECT d.tenant_id, d.id FROM __SCHEMA__.email_webhook_deliveries d
                        JOIN picked p ON p.tenant_id = d.tenant_id AND p.id = d.id FOR UPDATE OF d SKIP LOCKED)
                    UPDATE __SCHEMA__.email_webhook_deliveries d SET state = 'in_progress', lease_token = gen_random_uuid(),
                            lease_until = instant + make_interval(secs => $1), attempts = d.attempts + 1
                        FROM free f WHERE d.tenant_id = f.tenant_id AND d.id = f.id AND d.state = 'pending'
                        RETURNING d.tenant_id, d.id, d.endpoint_id, d.event_id, d.event_type, d.occurred_at,
                            d.include_recipient, d.lease_token, d.attempts, d.replay_id
                LOOP
                    -- An event removed by retention can no longer be sent.
                    IF taken.event_type <> 'webhook.test' AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_events e
                            WHERE e.tenant_id = taken.tenant_id AND e.id = taken.event_id) THEN
                        IF taken.replay_id IS NULL THEN
                            UPDATE __SCHEMA__.email_webhook_deliveries d SET state = 'cancelled', completed_at = instant,
                                    lease_token = NULL, lease_until = NULL
                                WHERE d.tenant_id = taken.tenant_id AND d.id = taken.id;
                        ELSE
                            DELETE FROM __SCHEMA__.email_webhook_attempts a
                                WHERE a.tenant_id = taken.tenant_id AND a.delivery_id = taken.id;
                            DELETE FROM __SCHEMA__.email_webhook_deliveries d
                                WHERE d.tenant_id = taken.tenant_id AND d.id = taken.id;
                        END IF;
                        CONTINUE;
                    END IF;
                    RETURN QUERY
                        SELECT taken.tenant_id, taken.id, taken.lease_token, taken.endpoint_id, w.url, taken.attempts,
                            taken.event_id, taken.event_type, taken.occurred_at, e.message_id,
                            e.recipient_index::integer, e.sequence, e.transport, e.attempt, e.smtp_code::integer,
                            e.enhanced_status, e.reason,
                            -- Only where the endpoint asked for it then and still does, and while the message has it.
                            CASE WHEN taken.include_recipient AND w.include_recipient AND e.recipient_index IS NOT NULL
                                THEN o.recipients[e.recipient_index + 1] END::text,
                            w.secret_id, w.secret_key_id, w.secret_envelope,
                            CASE WHEN w.previous_expires_at > instant THEN w.previous_secret_id END,
                            CASE WHEN w.previous_expires_at > instant THEN w.previous_secret_key_id END,
                            CASE WHEN w.previous_expires_at > instant THEN w.previous_secret_envelope END
                        FROM __SCHEMA__.email_webhook_endpoints w
                        LEFT JOIN __SCHEMA__.email_events e ON e.tenant_id = taken.tenant_id AND e.id = taken.event_id
                        LEFT JOIN __SCHEMA__.email_outbox o ON o.tenant_id = e.tenant_id AND o.id = e.message_id
                        WHERE w.tenant_id = taken.tenant_id AND w.id = taken.endpoint_id;
                END LOOP;
            END
            $function$;

        -- organization, delivery, lease, status code, duration in ms, failure or null, seconds to the next attempt or
        -- null. 0 the lease was lost, 1 recorded, 2 recorded and the endpoint disabled.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_webhook_complete(uuid, uuid, uuid, integer, integer, text,
            double precision) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE instant timestamptz := clock_timestamp(); target uuid; ends boolean;
                endpoint __SCHEMA__.email_webhook_endpoints%ROWTYPE; sent __SCHEMA__.email_webhook_deliveries%ROWTYPE;
            BEGIN
                SELECT d.endpoint_id INTO target FROM __SCHEMA__.email_webhook_deliveries d WHERE d.tenant_id = $1 AND d.id = $2;
                -- The endpoint first, as the changes an administrator makes do.
                SELECT w.* INTO endpoint FROM __SCHEMA__.email_webhook_endpoints w
                    WHERE w.tenant_id = $1 AND w.id = target FOR UPDATE;
                IF NOT FOUND THEN RETURN 0; END IF;
                SELECT d.* INTO sent FROM __SCHEMA__.email_webhook_deliveries d
                    WHERE d.tenant_id = $1 AND d.id = $2 AND d.state = 'in_progress' AND d.lease_token = $3 FOR UPDATE;
                IF NOT FOUND THEN RETURN 0; END IF;
                INSERT INTO __SCHEMA__.email_webhook_attempts(tenant_id, delivery_id, number, status_code, duration_ms, failure)
                    VALUES ($1, $2, sent.attempts, $4, greatest($5, 0), $6) ON CONFLICT DO NOTHING;
                IF $6 IS NULL THEN
                    UPDATE __SCHEMA__.email_webhook_deliveries d SET state = 'succeeded', completed_at = instant,
                            lease_token = NULL, lease_until = NULL
                        WHERE d.tenant_id = $1 AND d.id = $2;
                    UPDATE __SCHEMA__.email_webhook_endpoints w SET failing_since = NULL, last_success_at = instant,
                            last_status = $4, last_failure = NULL,
                            state = CASE WHEN w.state = 'pending' AND sent.event_type = 'webhook.test' THEN 'active'
                                ELSE w.state END
                        WHERE w.tenant_id = $1 AND w.id = target;
                    RETURN 1;
                END IF;
                ends := $7 IS NULL OR sent.attempts >= 10;
                UPDATE __SCHEMA__.email_webhook_deliveries d SET state = CASE WHEN ends THEN 'failed' ELSE 'pending' END,
                        completed_at = CASE WHEN ends THEN instant END,
                        next_attempt_at = instant + make_interval(secs => COALESCE($7, 0)), lease_token = NULL, lease_until = NULL
                    WHERE d.tenant_id = $1 AND d.id = $2;
                UPDATE __SCHEMA__.email_webhook_endpoints w SET last_failure_at = instant, last_failure = $6, last_status = $4,
                        -- A failed test says that nothing is delivered yet, not that deliveries have been failing.
                        failing_since = CASE WHEN sent.event_type = 'webhook.test' THEN w.failing_since
                            ELSE COALESCE(w.failing_since, instant) END
                    WHERE w.tenant_id = $1 AND w.id = target
                    RETURNING w.* INTO endpoint;
                IF endpoint.state <> 'disabled' AND ($4 = 410 OR endpoint.failing_since <= instant - interval '5 days') THEN
                    PERFORM __SCHEMA__.rystem_webhook_cancel($1, target, false);
                    UPDATE __SCHEMA__.email_webhook_endpoints w SET state = 'disabled',
                            disabled_reason = CASE WHEN $4 = 410 THEN 'gone' ELSE 'failing' END,
                            version = w.version + 1, updated_at = instant
                        WHERE w.tenant_id = $1 AND w.id = target;
                    PERFORM __SCHEMA__.rystem_webhook_audit($1, NULL, 'webhook.disabled_automatically', target);
                    RETURN 2;
                END IF;
                RETURN 1;
            END
            $function$;

        -- organization, delivery, lease, seconds. Nothing was sent, so no attempt is used.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_webhook_postpone(uuid, uuid, uuid, double precision) RETURNS void
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            UPDATE __SCHEMA__.email_webhook_deliveries d SET state = 'pending', attempts = greatest(d.attempts - 1, 0),
                    next_attempt_at = clock_timestamp() + make_interval(secs => $4), lease_token = NULL, lease_until = NULL
                WHERE d.tenant_id = $1 AND d.id = $2 AND d.state = 'in_progress' AND d.lease_token = $3
            $function$;

        -- Deliveries that are due, for the autoscaler: a number with nothing about anyone.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_webhook_backlog() RETURNS bigint
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT count(*) FROM (
                (SELECT 1 FROM __SCHEMA__.email_webhook_endpoints w
                    JOIN __SCHEMA__.tenants t ON t.id = w.tenant_id AND t.active
                    CROSS JOIN LATERAL (
                        (SELECT 1 FROM __SCHEMA__.email_webhook_deliveries d
                            WHERE w.state = 'active' AND d.tenant_id = w.tenant_id AND d.endpoint_id = w.id
                                AND d.state = 'pending' AND d.replay_id IS NULL
                                AND d.next_attempt_at <= statement_timestamp() LIMIT 100000)
                        UNION ALL
                        (SELECT 1 FROM __SCHEMA__.email_webhook_deliveries d
                            WHERE w.state = 'active' AND d.tenant_id = w.tenant_id AND d.endpoint_id = w.id
                                AND d.state = 'pending' AND d.replay_id IS NOT NULL
                                AND d.next_attempt_at <= statement_timestamp() LIMIT 100000)
                        UNION ALL
                        (SELECT 1 FROM __SCHEMA__.email_webhook_deliveries d
                            WHERE w.state = 'pending' AND d.tenant_id = w.tenant_id AND d.endpoint_id = w.id
                                AND d.state = 'pending' AND d.event_type = 'webhook.test'
                                AND d.next_attempt_at <= statement_timestamp() LIMIT 100000)
                    ) q
                    WHERE w.state <> 'disabled')
                UNION ALL
                (SELECT 1 FROM __SCHEMA__.email_webhook_deliveries d
                    JOIN __SCHEMA__.email_webhook_endpoints w ON w.tenant_id = d.tenant_id AND w.id = d.endpoint_id
                    JOIN __SCHEMA__.tenants t ON t.id = w.tenant_id AND t.active
                    WHERE d.state = 'in_progress' AND (w.state = 'active' OR w.state = 'pending' AND d.event_type = 'webhook.test'))
                LIMIT 100000) due
            $function$;

        -- As schema 68, and webhook deliveries with their attempts after 30 days (003-FR-021); a replaced secret that
        -- no longer signs is erased.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_outbox_retention()
        RETURNS TABLE (purged integer,deleted integer)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE cutoff timestamptz:=clock_timestamp(); target_tenant uuid; item record;
            scrubbed integer:=0; removed integer:=0; started timestamptz;
        BEGIN
            -- Events have their own age (003-FR-021): 30 days, whether or not their message still exists.
            DELETE FROM __SCHEMA__.email_events e WHERE (e.tenant_id,e.message_id,e.sequence) IN (
                SELECT o.tenant_id,o.message_id,o.sequence FROM __SCHEMA__.email_events o
                WHERE o.occurred_at<=cutoff-interval '720 hours' ORDER BY o.occurred_at LIMIT 10000 FOR UPDATE SKIP LOCKED);
            -- Each event makes up to five deliveries, so far more of them go in a run than events: up to 200,000, for
            -- as long as five seconds.
            started:=clock_timestamp();
            FOR batch IN 1..20 LOOP
                WITH old AS (SELECT d.tenant_id, d.id FROM __SCHEMA__.email_webhook_deliveries d
                        WHERE d.created_at<=cutoff-interval '720 hours' ORDER BY d.created_at LIMIT 10000 FOR UPDATE SKIP LOCKED),
                    attempted AS (DELETE FROM __SCHEMA__.email_webhook_attempts a USING old
                        WHERE a.tenant_id=old.tenant_id AND a.delivery_id=old.id)
                DELETE FROM __SCHEMA__.email_webhook_deliveries d USING old WHERE d.tenant_id=old.tenant_id AND d.id=old.id;
                EXIT WHEN NOT FOUND OR clock_timestamp()-started>=interval '5 seconds';
            END LOOP;
            UPDATE __SCHEMA__.email_webhook_endpoints w SET previous_secret_id=NULL, previous_secret_key_id=NULL,
                    previous_secret_envelope=NULL, previous_expires_at=NULL
                WHERE w.previous_expires_at<=cutoff;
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

        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_mail_event_append(uuid, text, uuid, integer, smallint, integer, smallint, text, text, text),
            __SCHEMA__.rystem_webhook_audit(uuid, uuid, text, uuid), __SCHEMA__.rystem_webhook_cancel(uuid, uuid, boolean),
            __SCHEMA__.rystem_webhook_action(uuid), __SCHEMA__.rystem_webhook_list(uuid, uuid, bigint),
            __SCHEMA__.rystem_webhook_create(uuid, uuid, bigint, uuid, text, text[], boolean, uuid, text, bytea),
            __SCHEMA__.rystem_webhook_update(uuid, uuid, bigint, uuid, text, text[], boolean, bigint),
            __SCHEMA__.rystem_webhook_set_enabled(uuid, uuid, bigint, uuid, boolean, bigint),
            __SCHEMA__.rystem_webhook_delete(uuid, uuid, bigint, uuid, bigint),
            __SCHEMA__.rystem_webhook_test(uuid, uuid, bigint, uuid, uuid),
            __SCHEMA__.rystem_webhook_rotate(uuid, uuid, bigint, uuid, uuid, text, bytea, integer, bigint),
            __SCHEMA__.rystem_webhook_deliveries(uuid, uuid, bigint, uuid, text, uuid, integer),
            __SCHEMA__.rystem_webhook_redeliver(uuid, uuid, bigint, uuid, uuid),
            __SCHEMA__.rystem_webhook_replay(uuid, uuid, bigint, uuid, timestamptz, timestamptz, text[], uuid),
            __SCHEMA__.rystem_webhook_claim(integer, integer),
            __SCHEMA__.rystem_webhook_complete(uuid, uuid, uuid, integer, integer, text, double precision),
            __SCHEMA__.rystem_webhook_postpone(uuid, uuid, uuid, double precision), __SCHEMA__.rystem_webhook_backlog()
            FROM PUBLIC;
        """;
}
