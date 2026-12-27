namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration073LateUsage
{
    internal const string Sql = """
        -- Usage accepted before a suspension or cancellation is taken by the hub for a short while (013-AC-24 to AC-28).
        -- stopped_at: since when, as the platform learnt it; ended_at: as the hub's reconciliation says; cut_at: where the
        -- usage of the last stop that ended was cut.
        ALTER TABLE __SCHEMA__.marketplace_subscriptions
            ADD COLUMN IF NOT EXISTS stopped_at timestamptz,
            ADD COLUMN IF NOT EXISTS ended_at timestamptz,
            ADD COLUMN IF NOT EXISTS cut_at timestamptz;
        -- A batch the hub will never take: kept, not sent again.
        ALTER TABLE __SCHEMA__.marketplace_usage_batches ADD COLUMN IF NOT EXISTS lost_at timestamptz;
        -- What waits is looked for on every claim: what was set aside stays out of it.
        CREATE INDEX IF NOT EXISTS marketplace_usage_batches_waiting ON __SCHEMA__.marketplace_usage_batches(due_at)
            WHERE reported_at IS NULL AND lost_at IS NULL;
        DROP INDEX IF EXISTS __SCHEMA__.marketplace_usage_batches_due;

        -- Whoever changes the state. What waits is sent at once: the hub takes it for a short while only, and again
        -- after a reinstatement.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_marketplace_stopped() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF NEW.state IN ('suspended', 'unsubscribed') THEN
                    NEW.stopped_at := LEAST(NEW.stopped_at, NEW.state_at);
                ELSIF NEW.state = 'active' THEN
                    NEW.cut_at := COALESCE(LEAST(NEW.stopped_at, NEW.ended_at), NEW.cut_at);
                    NEW.stopped_at := NULL;
                    NEW.ended_at := NULL;
                ELSE
                    RETURN NEW;
                END IF;
                NEW.usage_read_due := clock_timestamp();
                UPDATE __SCHEMA__.marketplace_usage_batches b SET due_at = clock_timestamp()
                    WHERE b.subscription_id = NEW.subscription_id AND b.reported_at IS NULL AND b.lost_at IS NULL
                        AND (b.lease_until IS NULL OR b.lease_until <= clock_timestamp());
                RETURN NEW;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_marketplace_stopped() FROM PUBLIC;
        DROP TRIGGER IF EXISTS marketplace_subscriptions_stopped ON __SCHEMA__.marketplace_subscriptions;
        CREATE TRIGGER marketplace_subscriptions_stopped BEFORE UPDATE ON __SCHEMA__.marketplace_subscriptions
            FOR EACH ROW WHEN (OLD.state IS DISTINCT FROM NEW.state)
            EXECUTE FUNCTION __SCHEMA__.rystem_marketplace_stopped();

        UPDATE __SCHEMA__.marketplace_subscriptions SET stopped_at = state_at, usage_read_due = clock_timestamp()
            WHERE state IN ('suspended', 'unsubscribed') AND stopped_at IS NULL;
        UPDATE __SCHEMA__.marketplace_usage_batches SET due_at = clock_timestamp()
            WHERE reported_at IS NULL AND lost_at IS NULL;

        -- As migration 071. Usage of a subscription just stopped goes first, and a batch holds one UTC day and one side
        -- of a stop only.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_marketplace_usage_claim(uuid, integer, integer, jsonb)
            RETURNS TABLE (batch uuid, subscription text, tag text, units integer, happened timestamptz, tries integer)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE chosen uuid; urgent boolean; organization uuid; owner text; kind text; oldest timestamptz;
                stop timestamptz; earlier timestamptz; messages uuid[]; total integer; latest timestamptz;
            BEGIN
                SELECT b.id, m.state IN ('suspended', 'unsubscribed')
                            AND m.stopped_at > clock_timestamp() - interval '48 hours'
                    INTO chosen, urgent
                    FROM __SCHEMA__.marketplace_usage_batches b
                    JOIN __SCHEMA__.marketplace_subscriptions m ON m.subscription_id = b.subscription_id
                    WHERE b.reported_at IS NULL AND b.lost_at IS NULL AND b.due_at <= clock_timestamp()
                        AND (b.lease_until IS NULL OR b.lease_until <= clock_timestamp())
                    ORDER BY 2 DESC NULLS LAST, b.due_at LIMIT 1 FOR UPDATE OF b SKIP LOCKED;
                IF urgent IS NOT TRUE THEN
                    SELECT w.tenant_id, m.subscription_id, w.meter, w.accepted_at,
                            LEAST(m.stopped_at, m.ended_at), m.cut_at
                        INTO organization, owner, kind, oldest, stop, earlier
                        FROM __SCHEMA__.marketplace_subscriptions m
                        CROSS JOIN LATERAL (SELECT u.tenant_id, u.meter, u.accepted_at
                            FROM __SCHEMA__.marketplace_usage u
                            WHERE u.tenant_id = m.tenant_id AND u.batch_id IS NULL AND $4->>u.meter IS NOT NULL
                            ORDER BY u.accepted_at LIMIT 1 FOR UPDATE SKIP LOCKED) w
                        WHERE m.state IN ('suspended', 'unsubscribed')
                            AND m.stopped_at > clock_timestamp() - interval '48 hours'
                        ORDER BY w.accepted_at LIMIT 1;
                    IF FOUND THEN
                        chosen := NULL;
                    ELSIF chosen IS NULL THEN
                        SELECT u.tenant_id, m.subscription_id, u.meter, u.accepted_at,
                                LEAST(m.stopped_at, m.ended_at), m.cut_at
                            INTO organization, owner, kind, oldest, stop, earlier
                            FROM __SCHEMA__.marketplace_usage u
                            JOIN __SCHEMA__.marketplace_subscriptions m ON m.tenant_id = u.tenant_id
                            WHERE u.batch_id IS NULL AND $4->>u.meter IS NOT NULL
                            ORDER BY u.accepted_at LIMIT 1 FOR UPDATE OF u SKIP LOCKED;
                        IF NOT FOUND THEN RETURN; END IF;
                    END IF;
                END IF;
                -- Ten calls of the budget are kept for confirm and status. Usage that waits merges meanwhile.
                IF NOT __SCHEMA__.rystem_marketplace_hub_take(10) THEN RETURN; END IF;
                IF chosen IS NULL THEN
                    WITH waiting AS MATERIALIZED (
                        SELECT u.message_id, u.quantity, u.accepted_at FROM __SCHEMA__.marketplace_usage u
                        WHERE u.tenant_id = organization AND u.meter = kind AND u.batch_id IS NULL
                            AND (u.accepted_at AT TIME ZONE 'UTC')::date = (oldest AT TIME ZONE 'UTC')::date
                            AND (stop IS NULL OR (u.accepted_at < stop) = (oldest < stop))
                            AND (earlier IS NULL OR (u.accepted_at < earlier) = (oldest < earlier))
                        ORDER BY u.accepted_at, u.message_id LIMIT $3 FOR UPDATE SKIP LOCKED
                    ), counted AS (
                        SELECT w.*, sum(w.quantity) OVER (ORDER BY w.accepted_at, w.message_id) AS running FROM waiting w
                    )
                    SELECT array_agg(c.message_id), sum(c.quantity), max(c.accepted_at) INTO messages, total, latest
                        FROM counted c WHERE c.running <= $3 OR c.running = c.quantity;
                    IF messages IS NULL THEN RETURN; END IF;
                    chosen := gen_random_uuid();
                    INSERT INTO __SCHEMA__.marketplace_usage_batches(id, tenant_id, subscription_id, meter, tag_code,
                            quantity, occurred_at)
                        VALUES (chosen, organization, owner, kind, $4->>kind, total, latest);
                    UPDATE __SCHEMA__.marketplace_usage u SET batch_id = chosen
                        WHERE u.tenant_id = organization AND u.meter = kind AND u.message_id = ANY(messages);
                END IF;
                RETURN QUERY UPDATE __SCHEMA__.marketplace_usage_batches b SET lease_id = $1,
                    lease_until = clock_timestamp() + make_interval(secs => $2), attempts = b.attempts + 1
                    WHERE b.id = chosen
                    RETURNING b.id, b.subscription_id, b.tag_code, b.quantity, b.occurred_at, b.attempts;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_marketplace_usage_claim(uuid, integer, integer, jsonb) FROM PUBLIC;

        -- batch, lease, reported, error, retry seconds, what the hub said it costs. What the hub received is recorded
        -- whoever held the lease. For a stopped subscription 'subscription_not_active' (409) is final for the usage
        -- named: a batch of several instants is split by time, and only what cannot be split is set aside.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_marketplace_usage_result(uuid, uuid, boolean, text, integer, jsonb)
            RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE owner text; kept __SCHEMA__.marketplace_subscriptions%ROWTYPE;
                item __SCHEMA__.marketplace_usage_batches%ROWTYPE; stopped boolean; definitive boolean; pivot timestamptz;
                part uuid; later boolean;
            BEGIN
                SELECT b.subscription_id INTO owner FROM __SCHEMA__.marketplace_usage_batches b WHERE b.id = $1;
                IF NOT FOUND THEN RETURN false; END IF;
                -- As events and status reads: one change at a time for a subscription.
                PERFORM pg_advisory_xact_lock(hashtextextended('rystem.marketplace:' || owner, 0));
                SELECT * INTO kept FROM __SCHEMA__.marketplace_subscriptions m WHERE m.subscription_id = owner;
                SELECT * INTO item FROM __SCHEMA__.marketplace_usage_batches b
                    WHERE b.id = $1 AND b.reported_at IS NULL AND ($3 OR b.lease_id = $2 AND b.lost_at IS NULL)
                    FOR UPDATE;
                IF NOT FOUND THEN RETURN false; END IF;
                IF $3 THEN
                    UPDATE __SCHEMA__.marketplace_usage_batches b SET reported_at = clock_timestamp(), lost_at = NULL,
                        lease_id = NULL, lease_until = NULL, error = NULL,
                        rated_pau = ($6->>'ratedPau')::numeric,
                        included_quantity = ($6->>'includedQuantity')::numeric,
                        billable_quantity = ($6->>'billableQuantity')::numeric,
                        remaining_quantity = ($6->>'remainingQuantity')::numeric
                        WHERE b.id = $1;
                    -- The hub's days changed: read them within five minutes.
                    UPDATE __SCHEMA__.marketplace_subscriptions m
                        SET usage_read_due = LEAST(m.usage_read_due, clock_timestamp() + interval '5 minutes')
                        WHERE m.subscription_id = owner AND m.usage_read_due IS NOT NULL;
                    RETURN true;
                END IF;
                stopped := COALESCE(kept.state IN ('suspended', 'unsubscribed'), false);
                definitive := stopped AND COALESCE($4 = 'subscription_not_active'
                    OR $4 = 'idempotency_conflict' AND kept.state = 'unsubscribed', false);
                UPDATE __SCHEMA__.marketplace_usage_batches b SET lease_id = NULL, lease_until = NULL,
                    error = left($4, 100),
                    -- The hub takes late usage for a short while: a passing failure is tried again quickly.
                    due_at = clock_timestamp() + CASE
                        WHEN definitive THEN interval '1 hour'
                        WHEN stopped AND b.occurred_at > clock_timestamp() - interval '24 hours'
                            THEN make_interval(secs => LEAST($5, 60))
                        WHEN stopped THEN interval '1 hour'
                        ELSE make_interval(secs => $5) END
                    WHERE b.id = $1;
                IF NOT definitive THEN RETURN true; END IF;

                -- No part passes when the latest instant is older than the hub takes, or after the widest window of a
                -- cancellation: such a batch is not split.
                IF $4 = 'subscription_not_active' AND item.occurred_at > clock_timestamp() - interval '24 hours'
                    AND NOT COALESCE(kept.state = 'unsubscribed'
                        AND LEAST(kept.stopped_at, kept.ended_at) < clock_timestamp() - interval '20 hours', false) THEN
                    SELECT i.at INTO pivot FROM (
                        SELECT d.at, row_number() OVER (ORDER BY d.at) AS place, count(*) OVER () AS total
                        FROM (SELECT DISTINCT u.accepted_at AS at FROM __SCHEMA__.marketplace_usage u
                            WHERE u.tenant_id = item.tenant_id AND u.batch_id = $1) d) i
                        WHERE i.total > 1 AND i.place = i.total / 2 + 1;
                END IF;
                IF pivot IS NOT NULL THEN
                    -- The part before the hub's own instant is offered again first.
                    FOREACH later IN ARRAY ARRAY[false, true] LOOP
                        part := gen_random_uuid();
                        INSERT INTO __SCHEMA__.marketplace_usage_batches(id, tenant_id, subscription_id, meter,
                                tag_code, quantity, occurred_at, created_at, error)
                            SELECT part, item.tenant_id, item.subscription_id, item.meter, item.tag_code,
                                    sum(u.quantity), max(u.accepted_at), item.created_at, left($4, 100)
                                FROM __SCHEMA__.marketplace_usage u
                                WHERE u.tenant_id = item.tenant_id AND u.batch_id = $1
                                    AND (u.accepted_at >= pivot) = later;
                        UPDATE __SCHEMA__.marketplace_usage u SET batch_id = part
                            WHERE u.tenant_id = item.tenant_id AND u.batch_id = $1 AND (u.accepted_at >= pivot) = later;
                    END LOOP;
                    DELETE FROM __SCHEMA__.marketplace_usage_batches b WHERE b.id = $1;
                ELSIF kept.state = 'unsubscribed' THEN
                    UPDATE __SCHEMA__.marketplace_usage_batches b SET lost_at = clock_timestamp() WHERE b.id = $1;
                END IF;
                -- What is younger than a refused instant would be refused too. Not so when the refusal was for its age, and
                -- not what was already sent once: the hub may have it, and says so when asked again.
                IF $4 = 'subscription_not_active' AND item.occurred_at > clock_timestamp() - interval '23 hours' THEN
                    UPDATE __SCHEMA__.marketplace_usage_batches b SET error = left($4, 100),
                        lost_at = CASE WHEN kept.state = 'unsubscribed' THEN clock_timestamp() END,
                        due_at = clock_timestamp() + interval '1 hour'
                        WHERE b.subscription_id = owner AND b.id <> $1 AND b.reported_at IS NULL AND b.lost_at IS NULL
                            AND b.attempts = 0
                            AND (b.lease_until IS NULL OR b.lease_until <= clock_timestamp())
                            AND (SELECT min(u.accepted_at) FROM __SCHEMA__.marketplace_usage u
                                WHERE u.tenant_id = b.tenant_id AND u.batch_id = b.id) >= item.occurred_at;
                END IF;
                RETURN true;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_marketplace_usage_result(uuid, uuid, boolean, text, integer, jsonb) FROM PUBLIC;

        -- As migration 071, keeping the instant at which the hub says the subscription ended.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_marketplace_usage_read_apply(jsonb) RETURNS void
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                UPDATE __SCHEMA__.marketplace_subscriptions m SET
                    usage_days = COALESCE($1->'days', m.usage_days),
                    usage_billed = COALESCE(($1->>'billed')::boolean, m.usage_billed),
                    ended_at = COALESCE(($1->>'endedAt')::timestamptz, m.ended_at),
                    usage_read_at = CASE WHEN $1->>'error' IS NULL THEN clock_timestamp() ELSE m.usage_read_at END,
                    usage_read_error = left($1->>'error', 100),
                    usage_read_due = clock_timestamp() + CASE
                        WHEN $1->>'error' IS NOT NULL THEN make_interval(secs => ($1->>'retrySeconds')::integer)
                        WHEN m.state = 'unsubscribed' THEN interval '1 day' ELSE interval '1 hour' END
                    WHERE m.subscription_id = $1->>'subscriptionId';
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_marketplace_usage_read_apply(jsonb) FROM PUBLIC;

        -- As migration 071, with what was set aside.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_marketplace_purge() RETURNS void
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DELETE FROM __SCHEMA__.marketplace_usage u USING __SCHEMA__.marketplace_usage_batches b
                WHERE u.batch_id = b.id AND COALESCE(b.reported_at, b.lost_at) < clock_timestamp() - interval '400 days';
            DELETE FROM __SCHEMA__.marketplace_usage_batches b
                WHERE COALESCE(b.reported_at, b.lost_at) < clock_timestamp() - interval '400 days'
                AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.marketplace_usage u WHERE u.batch_id = b.id);
            DELETE FROM __SCHEMA__.marketplace_events e WHERE e.received_at < clock_timestamp() - interval '400 days';
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_marketplace_purge() FROM PUBLIC;

        -- As migration 071: what was set aside is not waiting, and is shown apart.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_marketplace_overview(uuid, uuid, bigint) RETURNS jsonb
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT COALESCE((SELECT jsonb_agg(to_jsonb(v) - 'created' ORDER BY v.created DESC, v."subscriptionId") FROM (
                SELECT m.subscription_id AS "subscriptionId", m.tenant_id AS "organizationId", t.name AS "organizationName",
                    m.state, m.plan_id AS "planId", m.is_test AS "isTest", m.problem, m.confirm_error AS "confirmError",
                    m.status_error AS "statusError", m.status_checked_at AS "statusCheckedAt", m.created_at AS created,
                    COALESCE(m.allowances, '[]'::jsonb) AS allowances, m.usage_billed AS billed,
                    m.usage_read_at AS "usageReadAt", m.usage_read_error AS "usageReadError",
                    -- The latest three days, as the hub gave them.
                    (SELECT COALESCE(jsonb_agg(d.day ORDER BY d.day->>'date' DESC), '[]'::jsonb) FROM (
                        SELECT e.day FROM jsonb_array_elements(m.usage_days) e(day)
                        ORDER BY e.day->>'date' DESC LIMIT 3) d) AS days,
                    (SELECT COALESCE(jsonb_agg(jsonb_build_object('meter', p.meter, 'units', p.units, 'oldestAt', p.oldest)
                            ORDER BY p.meter), '[]'::jsonb) FROM (
                        SELECT q.meter, sum(q.quantity) AS units, min(q.at) AS oldest FROM (
                            SELECT u.meter, u.quantity, u.accepted_at AS at FROM __SCHEMA__.marketplace_usage u
                                WHERE u.tenant_id = m.tenant_id AND u.batch_id IS NULL
                            UNION ALL SELECT b.meter, b.quantity, b.occurred_at FROM __SCHEMA__.marketplace_usage_batches b
                                WHERE b.tenant_id = m.tenant_id AND b.reported_at IS NULL AND b.lost_at IS NULL) q
                        GROUP BY q.meter) p) AS pending,
                    (SELECT COALESCE(jsonb_agg(jsonb_build_object('meter', p.meter, 'units', p.units, 'oldestAt', p.oldest)
                            ORDER BY p.meter), '[]'::jsonb) FROM (
                        SELECT b.meter, sum(b.quantity) AS units, min(b.occurred_at) AS oldest
                        FROM __SCHEMA__.marketplace_usage_batches b
                        WHERE b.tenant_id = m.tenant_id AND b.lost_at IS NOT NULL
                        GROUP BY b.meter) p) AS lost,
                    (SELECT b.error FROM __SCHEMA__.marketplace_usage_batches b
                        WHERE b.tenant_id = m.tenant_id AND b.reported_at IS NULL AND b.lost_at IS NULL
                            AND b.error IS NOT NULL
                        ORDER BY b.created_at LIMIT 1) AS "reportError"
                FROM __SCHEMA__.marketplace_subscriptions m
                LEFT JOIN __SCHEMA__.tenants t ON t.id = m.tenant_id
                ORDER BY m.created_at DESC LIMIT 500) v), '[]'::jsonb)
            WHERE EXISTS (SELECT 1 FROM __SCHEMA__.administrators a WHERE a.tenant_id = $1 AND a.id = $2
                AND a.version = $3 AND a.is_bootstrap AND a.enabled AND NOT a.must_change_password)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_platform_marketplace_overview(uuid, uuid, bigint) FROM PUBLIC;
        """;
}
