namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration071
{
    internal const string Sql = """
        -- Administrators who sign in with Microsoft Entra ID: identified by tenant and object ID alone, never by name
        -- or mail address, and without a password here.
        ALTER TABLE __SCHEMA__.administrators
            ADD COLUMN IF NOT EXISTS entra_tenant_id uuid,
            ADD COLUMN IF NOT EXISTS entra_object_id uuid,
            ADD COLUMN IF NOT EXISTS entra_label text CHECK (length(entra_label) <= 320),
            DROP CONSTRAINT IF EXISTS administrators_entra,
            ADD CONSTRAINT administrators_entra CHECK ((entra_tenant_id IS NULL) = (entra_object_id IS NULL)
                AND (entra_object_id IS NULL OR password_hash = '!entra' AND NOT must_change_password AND NOT is_bootstrap));
        CREATE UNIQUE INDEX IF NOT EXISTS administrators_entra_account
            ON __SCHEMA__.administrators(entra_tenant_id, entra_object_id, tenant_id) WHERE entra_object_id IS NOT NULL;

        -- Selling through Licensing Hub (013, ADR 0276). Everything here stays empty on a self-run installation.

        -- One Marketplace purchase is one organization. state_at is the time of what set the state, so that an event
        -- arriving late cannot undo a newer one; revision grows with every event, so that a status read taken before
        -- one is discarded.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.marketplace_subscriptions (
            subscription_id text COLLATE "C" PRIMARY KEY CHECK (subscription_id ~ '^[A-Za-z0-9._:-]{1,128}$'),
            tenant_id uuid UNIQUE REFERENCES __SCHEMA__.tenants(id),
            state text NOT NULL DEFAULT 'pending' CHECK (state IN ('pending','active','suspended','unsubscribed')),
            state_at timestamptz NOT NULL DEFAULT '-infinity',
            details_at timestamptz NOT NULL DEFAULT '-infinity',
            revision bigint NOT NULL DEFAULT 0,
            offer_id text CHECK (length(offer_id) <= 200),
            plan_id text CHECK (length(plan_id) <= 200),
            seats integer CHECK (seats >= 0),
            is_test boolean NOT NULL DEFAULT false,
            is_free_trial boolean NOT NULL DEFAULT false,
            term_start timestamptz,
            term_end timestamptz,
            customer_name text CHECK (length(customer_name) <= 200),
            customer_email text CHECK (length(customer_email) <= 320),
            entra_tenant_id uuid,
            problem text CHECK (problem IN ('missing_activated_by')),
            confirm_due timestamptz,
            confirm_attempts integer NOT NULL DEFAULT 0,
            confirm_error text CHECK (length(confirm_error) <= 100),
            confirmed_at timestamptz,
            status_due timestamptz,
            status_checked_at timestamptz,
            status_error text CHECK (length(status_error) <= 100),
            allowances jsonb,
            -- The hub's own figures of the last days, as received: the platform computes no cost.
            usage_days jsonb,
            usage_billed boolean,
            usage_read_at timestamptz,
            usage_read_error text CHECK (length(usage_read_error) <= 100),
            usage_read_due timestamptz,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );

        -- Signed events already applied.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.marketplace_events (
            idempotency_key text COLLATE "C" PRIMARY KEY CHECK (length(idempotency_key) BETWEEN 1 AND 400),
            event_id text COLLATE "C" NOT NULL UNIQUE CHECK (length(event_id) BETWEEN 1 AND 200),
            event_type text NOT NULL CHECK (length(event_type) BETWEEN 1 AND 100),
            subscription_id text COLLATE "C",
            occurred_at timestamptz NOT NULL,
            received_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );
        CREATE INDEX IF NOT EXISTS marketplace_events_age ON __SCHEMA__.marketplace_events(received_at);

        -- A batch never changes once formed: its identifier is the Idempotency-Key and its row the body, with the tag
        -- its meter had then. The other numbers are what the hub answered; null is not rated.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.marketplace_usage_batches (
            id uuid PRIMARY KEY,
            tenant_id uuid NOT NULL,
            subscription_id text COLLATE "C" NOT NULL,
            meter text NOT NULL,
            tag_code text NOT NULL CHECK (length(tag_code) BETWEEN 1 AND 100),
            quantity integer NOT NULL CHECK (quantity > 0),
            occurred_at timestamptz NOT NULL,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            attempts integer NOT NULL DEFAULT 0,
            due_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            lease_id uuid,
            lease_until timestamptz,
            error text CHECK (length(error) <= 100),
            reported_at timestamptz,
            rated_pau numeric,
            included_quantity numeric,
            billable_quantity numeric,
            remaining_quantity numeric
        );
        CREATE INDEX IF NOT EXISTS marketplace_usage_batches_due ON __SCHEMA__.marketplace_usage_batches(due_at)
            WHERE reported_at IS NULL;
        CREATE INDEX IF NOT EXISTS marketplace_usage_batches_tenant
            ON __SCHEMA__.marketplace_usage_batches(tenant_id, created_at);
        -- One row for each thing counted: today each accepted message, on the meter 'email', written with it. No foreign
        -- keys: usage outlives the message, and the acceptance must take no further lock.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.marketplace_usage (
            tenant_id uuid NOT NULL,
            message_id uuid NOT NULL,
            meter text NOT NULL CHECK (meter ~ '^[a-z][a-z0-9_]{0,31}$'),
            quantity integer NOT NULL CHECK (quantity > 0),
            accepted_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            batch_id uuid REFERENCES __SCHEMA__.marketplace_usage_batches(id),
            PRIMARY KEY (tenant_id, message_id, meter)
        );
        CREATE INDEX IF NOT EXISTS marketplace_usage_waiting ON __SCHEMA__.marketplace_usage(accepted_at)
            WHERE batch_id IS NULL;
        CREATE INDEX IF NOT EXISTS marketplace_usage_tenant_waiting ON __SCHEMA__.marketplace_usage(tenant_id, accepted_at)
            WHERE batch_id IS NULL;
        CREATE INDEX IF NOT EXISTS marketplace_usage_batch ON __SCHEMA__.marketplace_usage(batch_id)
            WHERE batch_id IS NOT NULL;

        REVOKE ALL ON __SCHEMA__.marketplace_subscriptions, __SCHEMA__.marketplace_events,
            __SCHEMA__.marketplace_usage, __SCHEMA__.marketplace_usage_batches FROM PUBLIC;
        ALTER TABLE __SCHEMA__.marketplace_subscriptions ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.marketplace_subscriptions;
        CREATE POLICY tenant_scope ON __SCHEMA__.marketplace_subscriptions
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        ALTER TABLE __SCHEMA__.marketplace_usage ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.marketplace_usage;
        CREATE POLICY tenant_scope ON __SCHEMA__.marketplace_usage
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        ALTER TABLE __SCHEMA__.marketplace_usage_batches ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.marketplace_usage_batches;
        CREATE POLICY tenant_scope ON __SCHEMA__.marketplace_usage_batches
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);

        -- Every acceptance path inserts into the outbox after locking the organization, which state changes lock too:
        -- an acceptance is wholly before a suspension or refused after it.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_marketplace_gate() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF EXISTS (SELECT 1 FROM __SCHEMA__.marketplace_subscriptions m
                        WHERE m.tenant_id = NEW.tenant_id AND m.state <> 'active') THEN
                    RAISE EXCEPTION 'The subscription of this organization is not active.' USING ERRCODE = 'RY403';
                END IF;
                RETURN NEW;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_marketplace_gate() FROM PUBLIC;
        DROP TRIGGER IF EXISTS email_outbox_marketplace_gate ON __SCHEMA__.email_outbox;
        CREATE TRIGGER email_outbox_marketplace_gate BEFORE INSERT ON __SCHEMA__.email_outbox
            FOR EACH ROW EXECUTE FUNCTION __SCHEMA__.rystem_marketplace_gate();

        -- One unit for each recipient accepted for sending. Portal test sends are not billed.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_marketplace_record() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF NEW.origin IN ('api_key', 'mailbox') AND EXISTS (SELECT 1 FROM __SCHEMA__.marketplace_subscriptions m
                        WHERE m.tenant_id = NEW.tenant_id) THEN
                    INSERT INTO __SCHEMA__.marketplace_usage(tenant_id, message_id, meter, quantity)
                        VALUES (NEW.tenant_id, NEW.id, 'email', cardinality(NEW.recipients));
                END IF;
                RETURN NULL;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_marketplace_record() FROM PUBLIC;
        DROP TRIGGER IF EXISTS email_outbox_marketplace_record ON __SCHEMA__.email_outbox;
        CREATE TRIGGER email_outbox_marketplace_record AFTER INSERT ON __SCHEMA__.email_outbox
            FOR EACH ROW EXECUTE FUNCTION __SCHEMA__.rystem_marketplace_record();

        -- One signed event, checked by the application, in one transaction: duplicate, ignored or applied. The
        -- organization of a new purchase is created here. Events are serialized per subscription, then per
        -- organization, as acceptances are.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_marketplace_event(jsonb) RETURNS text
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE subscription text := $1->>'subscriptionId'; happened timestamptz := ($1->>'occurredAt')::timestamptz;
                target text := $1->>'state'; organization uuid; kept __SCHEMA__.marketplace_subscriptions%ROWTYPE;
                buyer jsonb := $1->'organization'; new_tenant uuid; administrator uuid;
            BEGIN
                IF subscription IS NOT NULL THEN
                    PERFORM pg_advisory_xact_lock(hashtextextended('rystem.marketplace:' || subscription, 0));
                END IF;
                INSERT INTO __SCHEMA__.marketplace_events(idempotency_key, event_id, event_type, subscription_id, occurred_at)
                    VALUES ($1->>'idempotencyKey', $1->>'eventId', $1->>'type', subscription, happened)
                    ON CONFLICT DO NOTHING;
                IF NOT FOUND THEN RETURN 'duplicate'; END IF;
                IF subscription IS NULL THEN RETURN 'ignored'; END IF;
                SELECT m.tenant_id INTO organization FROM __SCHEMA__.marketplace_subscriptions m
                    WHERE m.subscription_id = subscription;
                IF organization IS NOT NULL THEN
                    PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = organization FOR UPDATE;
                END IF;
                INSERT INTO __SCHEMA__.marketplace_subscriptions(subscription_id) VALUES (subscription)
                    ON CONFLICT (subscription_id) DO NOTHING;
                SELECT * INTO kept FROM __SCHEMA__.marketplace_subscriptions m WHERE m.subscription_id = subscription
                    FOR UPDATE;
                IF happened >= kept.details_at THEN
                    UPDATE __SCHEMA__.marketplace_subscriptions m SET details_at = happened,
                        offer_id = COALESCE($1->>'offerId', m.offer_id), plan_id = COALESCE($1->>'planId', m.plan_id),
                        seats = COALESCE(($1->>'seats')::integer, m.seats),
                        is_test = COALESCE(($1->>'isTest')::boolean, m.is_test),
                        is_free_trial = COALESCE(($1->>'isFreeTrial')::boolean, m.is_free_trial),
                        term_start = COALESCE(($1->>'termStart')::timestamptz, m.term_start),
                        term_end = COALESCE(($1->>'termEnd')::timestamptz, m.term_end),
                        customer_name = COALESCE($1->>'customerName', m.customer_name),
                        customer_email = COALESCE($1->>'customerEmail', m.customer_email)
                        WHERE m.subscription_id = subscription;
                END IF;
                -- Unsubscribed is final. Otherwise the newer of two changes wins, and an activation only completes a
                -- pending purchase.
                IF target IS NOT NULL AND kept.state <> 'unsubscribed' AND (target = 'unsubscribed'
                        OR happened >= kept.state_at AND (NOT COALESCE(($1->>'onlyFromPending')::boolean, false)
                            OR kept.state = 'pending')) THEN
                    UPDATE __SCHEMA__.marketplace_subscriptions m SET state = target,
                        state_at = greatest(m.state_at, happened),
                        confirm_due = CASE WHEN target IN ('active', 'unsubscribed') THEN NULL ELSE m.confirm_due END
                        WHERE m.subscription_id = subscription
                        RETURNING * INTO kept;
                END IF;
                IF buyer IS NOT NULL AND kept.tenant_id IS NULL AND kept.state <> 'unsubscribed' THEN
                    new_tenant := (buyer->>'tenantId')::uuid;
                    administrator := (buyer->>'administratorId')::uuid;
                    INSERT INTO __SCHEMA__.tenants(id, name) VALUES (new_tenant, buyer->>'name');
                    INSERT INTO __SCHEMA__.administrators(tenant_id, id, username, password_hash, must_change_password,
                            version, is_bootstrap, enabled, entra_tenant_id, entra_object_id, entra_label)
                        VALUES (new_tenant, administrator, buyer->>'username', '!entra', false, 0, false, true,
                            (buyer->>'entraTenantId')::uuid, (buyer->>'entraObjectId')::uuid, buyer->>'label');
                    INSERT INTO __SCHEMA__.organization_audit(id, tenant_id, actor_tenant_id, actor_administrator_id, action)
                        VALUES (gen_random_uuid(), new_tenant, new_tenant, administrator, 'organization.created');
                    INSERT INTO __SCHEMA__.administrator_audit(id, tenant_id, actor_administrator_id,
                            target_administrator_id, action)
                        VALUES (gen_random_uuid(), new_tenant, administrator, administrator, 'administrator.created');
                    UPDATE __SCHEMA__.marketplace_subscriptions m SET tenant_id = new_tenant,
                        entra_tenant_id = (buyer->>'entraTenantId')::uuid, problem = NULL,
                        confirm_due = CASE WHEN m.state = 'pending'
                            THEN clock_timestamp() + make_interval(secs => ($1->>'confirmDelaySeconds')::integer) END
                        WHERE m.subscription_id = subscription;
                ELSIF COALESCE(($1->>'missingBuyer')::boolean, false) AND kept.tenant_id IS NULL THEN
                    UPDATE __SCHEMA__.marketplace_subscriptions m SET problem = 'missing_activated_by'
                        WHERE m.subscription_id = subscription;
                END IF;
                -- Events are hints: the hub's status is read at once.
                UPDATE __SCHEMA__.marketplace_subscriptions m SET revision = m.revision + 1, updated_at = clock_timestamp(),
                    status_due = CASE WHEN m.state = 'unsubscribed' THEN NULL ELSE clock_timestamp() END
                    WHERE m.subscription_id = subscription;
                RETURN 'applied';
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_marketplace_event(jsonb) FROM PUBLIC;

        -- The hub allows 300 requests a minute for the key, whatever the number of replicas: one budget for all, a
        -- burst of 30 and 4 a second, so never more than 270 in a minute.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.marketplace_hub_budget (
            id boolean PRIMARY KEY DEFAULT true CHECK (id),
            tokens double precision NOT NULL,
            refilled_at timestamptz NOT NULL,
            paused_until timestamptz
        );
        INSERT INTO __SCHEMA__.marketplace_hub_budget(tokens, refilled_at) VALUES (30, clock_timestamp())
            ON CONFLICT DO NOTHING;
        REVOKE ALL ON TABLE __SCHEMA__.marketplace_hub_budget FROM PUBLIC;

        -- reserve. Takes one call, leaving at least the reserve. Only the claims below use it.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_marketplace_hub_take(integer) RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE budget __SCHEMA__.marketplace_hub_budget%ROWTYPE; instant timestamptz; available double precision;
            BEGIN
                SELECT * INTO budget FROM __SCHEMA__.marketplace_hub_budget FOR UPDATE;
                instant := clock_timestamp();
                available := least(30, budget.tokens + 4 * greatest(0, extract(epoch FROM instant - budget.refilled_at)));
                IF budget.paused_until > instant OR available < 1 + $1 THEN RETURN false; END IF;
                UPDATE __SCHEMA__.marketplace_hub_budget SET tokens = available - 1,
                    refilled_at = greatest(budget.refilled_at, instant);
                RETURN true;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_marketplace_hub_take(integer) FROM PUBLIC;

        -- seconds. The hub said the key's limit is reached: no replica calls it meanwhile.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_marketplace_hub_pause(integer) RETURNS void
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            UPDATE __SCHEMA__.marketplace_hub_budget SET
                paused_until = greatest(paused_until, clock_timestamp() + make_interval(secs => $1))
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_marketplace_hub_pause(integer) FROM PUBLIC;

        -- lease seconds. One purchase that is due for confirmation; no other replica takes it meanwhile.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_marketplace_confirm_claim(integer)
            RETURNS TABLE (subscription text, tries integer)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE chosen text;
            BEGIN
                SELECT c.subscription_id INTO chosen FROM __SCHEMA__.marketplace_subscriptions c
                    WHERE c.confirm_due <= clock_timestamp() AND c.state = 'pending' AND c.tenant_id IS NOT NULL
                    ORDER BY c.confirm_due LIMIT 1 FOR UPDATE SKIP LOCKED;
                IF chosen IS NULL THEN RETURN; END IF;
                IF NOT __SCHEMA__.rystem_marketplace_hub_take(0) THEN RETURN; END IF;
                RETURN QUERY UPDATE __SCHEMA__.marketplace_subscriptions m
                    SET confirm_due = clock_timestamp() + make_interval(secs => $1),
                        confirm_attempts = m.confirm_attempts + 1
                    WHERE m.subscription_id = chosen
                    RETURNING m.subscription_id, m.confirm_attempts;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_marketplace_confirm_claim(integer) FROM PUBLIC;

        -- subscription, confirmed, error, retry seconds.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_marketplace_confirm_result(text, boolean, text, integer)
            RETURNS void LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                PERFORM pg_advisory_xact_lock(hashtextextended('rystem.marketplace:' || $1, 0));
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id =
                    (SELECT m.tenant_id FROM __SCHEMA__.marketplace_subscriptions m WHERE m.subscription_id = $1) FOR UPDATE;
                IF $2 THEN
                    UPDATE __SCHEMA__.marketplace_subscriptions m SET
                        state = CASE WHEN m.state = 'pending' THEN 'active' ELSE m.state END,
                        state_at = CASE WHEN m.state = 'pending' THEN clock_timestamp() ELSE m.state_at END,
                        revision = m.revision + 1, confirmed_at = COALESCE(m.confirmed_at, clock_timestamp()),
                        confirm_due = NULL, confirm_error = NULL, updated_at = clock_timestamp(),
                        status_due = CASE WHEN m.state = 'unsubscribed' THEN NULL ELSE clock_timestamp() END
                        WHERE m.subscription_id = $1;
                ELSE
                    UPDATE __SCHEMA__.marketplace_subscriptions m SET
                        confirm_due = CASE WHEN m.state = 'pending' THEN clock_timestamp() + make_interval(secs => $4) END,
                        confirm_error = left($3, 100), updated_at = clock_timestamp()
                        WHERE m.subscription_id = $1;
                END IF;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_marketplace_confirm_result(text, boolean, text, integer) FROM PUBLIC;

        -- lease seconds. One subscription whose status is to be read, with the revision it is read at.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_marketplace_status_claim(integer)
            RETURNS TABLE (subscription text, at_revision bigint)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE chosen text;
            BEGIN
                SELECT c.subscription_id INTO chosen FROM __SCHEMA__.marketplace_subscriptions c
                    WHERE c.status_due <= clock_timestamp() AND c.state <> 'unsubscribed'
                    ORDER BY c.status_due LIMIT 1 FOR UPDATE SKIP LOCKED;
                IF chosen IS NULL THEN RETURN; END IF;
                IF NOT __SCHEMA__.rystem_marketplace_hub_take(0) THEN RETURN; END IF;
                RETURN QUERY UPDATE __SCHEMA__.marketplace_subscriptions m
                    SET status_due = clock_timestamp() + make_interval(secs => $1)
                    WHERE m.subscription_id = chosen
                    RETURNING m.subscription_id, m.revision;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_marketplace_status_claim(integer) FROM PUBLIC;

        -- What the hub's status said. A read older than an event is discarded and done again.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_marketplace_status_apply(jsonb) RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE subscription text := $1->>'subscriptionId'; kept __SCHEMA__.marketplace_subscriptions%ROWTYPE;
                next_state text;
            BEGIN
                PERFORM pg_advisory_xact_lock(hashtextextended('rystem.marketplace:' || subscription, 0));
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = (SELECT m.tenant_id
                    FROM __SCHEMA__.marketplace_subscriptions m WHERE m.subscription_id = subscription) FOR UPDATE;
                SELECT * INTO kept FROM __SCHEMA__.marketplace_subscriptions m WHERE m.subscription_id = subscription
                    FOR UPDATE;
                IF NOT FOUND THEN RETURN false; END IF;
                IF kept.revision <> ($1->>'revision')::bigint THEN
                    UPDATE __SCHEMA__.marketplace_subscriptions m SET status_due = clock_timestamp()
                        WHERE m.subscription_id = subscription AND m.state <> 'unsubscribed';
                    RETURN false;
                END IF;
                next_state := CASE WHEN kept.state = 'unsubscribed' THEN kept.state
                    ELSE COALESCE($1->>'state', kept.state) END;
                UPDATE __SCHEMA__.marketplace_subscriptions m SET state = next_state,
                    state_at = CASE WHEN next_state <> m.state THEN clock_timestamp() ELSE m.state_at END,
                    confirm_due = CASE WHEN next_state IN ('active', 'unsubscribed') THEN NULL ELSE m.confirm_due END,
                    plan_id = COALESCE($1->>'planId', m.plan_id),
                    term_start = COALESCE(($1->>'termStart')::timestamptz, m.term_start),
                    term_end = COALESCE(($1->>'termEnd')::timestamptz, m.term_end),
                    allowances = COALESCE($1->'allowances', m.allowances),
                    status_checked_at = CASE WHEN $1->>'error' IS NULL THEN clock_timestamp() ELSE m.status_checked_at END,
                    status_error = left($1->>'error', 100),
                    status_due = CASE WHEN next_state = 'unsubscribed' THEN NULL
                        ELSE clock_timestamp() + make_interval(secs => ($1->>'nextSeconds')::integer) END,
                    updated_at = clock_timestamp()
                    WHERE m.subscription_id = subscription;
                RETURN true;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_marketplace_status_apply(jsonb) FROM PUBLIC;

        -- The hub refused usage because the subscription is not active: stop sending now and read the status.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_marketplace_refused(text) RETURNS void
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                PERFORM pg_advisory_xact_lock(hashtextextended('rystem.marketplace:' || $1, 0));
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id =
                    (SELECT m.tenant_id FROM __SCHEMA__.marketplace_subscriptions m WHERE m.subscription_id = $1) FOR UPDATE;
                UPDATE __SCHEMA__.marketplace_subscriptions m SET state = 'suspended', state_at = clock_timestamp(),
                    revision = m.revision + 1, status_due = clock_timestamp(), updated_at = clock_timestamp()
                    WHERE m.subscription_id = $1 AND m.state = 'active';
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_marketplace_refused(text) FROM PUBLIC;

        -- lease, lease seconds, largest batch, tag of each meter. A batch that is due again, or a new one of the oldest
        -- waiting usage of a meter that has a tag.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_marketplace_usage_claim(uuid, integer, integer, jsonb)
            RETURNS TABLE (batch uuid, subscription text, tag text, units integer, happened timestamptz, tries integer)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE chosen uuid; organization uuid; owner text; kind text; messages uuid[]; total integer;
                latest timestamptz;
            BEGIN
                SELECT b.id INTO chosen FROM __SCHEMA__.marketplace_usage_batches b
                    WHERE b.reported_at IS NULL AND b.due_at <= clock_timestamp()
                        AND (b.lease_until IS NULL OR b.lease_until <= clock_timestamp())
                    ORDER BY b.due_at LIMIT 1 FOR UPDATE SKIP LOCKED;
                IF chosen IS NULL THEN
                    SELECT u.tenant_id, m.subscription_id, u.meter INTO organization, owner, kind
                        FROM __SCHEMA__.marketplace_usage u
                        JOIN __SCHEMA__.marketplace_subscriptions m ON m.tenant_id = u.tenant_id
                        WHERE u.batch_id IS NULL AND $4->>u.meter IS NOT NULL
                        ORDER BY u.accepted_at LIMIT 1 FOR UPDATE OF u SKIP LOCKED;
                    IF NOT FOUND THEN RETURN; END IF;
                END IF;
                -- Ten calls of the budget are kept for confirm and status. Usage that waits merges meanwhile.
                IF NOT __SCHEMA__.rystem_marketplace_hub_take(10) THEN RETURN; END IF;
                IF chosen IS NULL THEN
                    WITH waiting AS MATERIALIZED (
                        SELECT u.message_id, u.quantity, u.accepted_at FROM __SCHEMA__.marketplace_usage u
                        WHERE u.tenant_id = organization AND u.meter = kind AND u.batch_id IS NULL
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
        -- whoever held the lease.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_marketplace_usage_result(uuid, uuid, boolean, text, integer, jsonb)
            RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE owner text;
            BEGIN
                UPDATE __SCHEMA__.marketplace_usage_batches b SET
                    reported_at = CASE WHEN $3 THEN clock_timestamp() END, lease_id = NULL, lease_until = NULL,
                    error = CASE WHEN $3 THEN NULL ELSE left($4, 100) END,
                    rated_pau = CASE WHEN $3 THEN ($6->>'ratedPau')::numeric END,
                    included_quantity = CASE WHEN $3 THEN ($6->>'includedQuantity')::numeric END,
                    billable_quantity = CASE WHEN $3 THEN ($6->>'billableQuantity')::numeric END,
                    remaining_quantity = CASE WHEN $3 THEN ($6->>'remainingQuantity')::numeric END,
                    -- The hub takes nothing of a cancelled subscription any more: kept, and tried once a day.
                    due_at = CASE WHEN $3 THEN b.due_at
                        WHEN EXISTS (SELECT 1 FROM __SCHEMA__.marketplace_subscriptions m
                                WHERE m.subscription_id = b.subscription_id AND m.state = 'unsubscribed')
                            THEN clock_timestamp() + interval '1 day'
                        ELSE clock_timestamp() + make_interval(secs => $5) END
                    WHERE b.id = $1 AND b.reported_at IS NULL AND ($3 OR b.lease_id = $2)
                    RETURNING b.subscription_id INTO owner;
                IF NOT FOUND THEN RETURN false; END IF;
                -- The hub's days changed: read them within five minutes.
                IF $3 THEN
                    UPDATE __SCHEMA__.marketplace_subscriptions m
                        SET usage_read_due = LEAST(m.usage_read_due, clock_timestamp() + interval '5 minutes')
                        WHERE m.subscription_id = owner AND m.usage_read_due IS NOT NULL;
                END IF;
                RETURN true;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_marketplace_usage_result(uuid, uuid, boolean, text, integer, jsonb) FROM PUBLIC;

        -- lease seconds. The subscription whose days the hub should be asked for. Only shown, so it waits while the
        -- call budget is needed for what counts.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_marketplace_usage_read_claim(integer) RETURNS text
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE chosen text;
            BEGIN
                SELECT m.subscription_id INTO chosen FROM __SCHEMA__.marketplace_subscriptions m
                    WHERE m.state <> 'pending' AND COALESCE(m.usage_read_due, '-infinity') <= clock_timestamp()
                    ORDER BY m.usage_read_due NULLS FIRST LIMIT 1 FOR UPDATE SKIP LOCKED;
                IF chosen IS NULL OR NOT __SCHEMA__.rystem_marketplace_hub_take(20) THEN RETURN NULL; END IF;
                UPDATE __SCHEMA__.marketplace_subscriptions m
                    SET usage_read_due = clock_timestamp() + make_interval(secs => $1) WHERE m.subscription_id = chosen;
                RETURN chosen;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_marketplace_usage_read_claim(integer) FROM PUBLIC;

        -- {subscriptionId, billed, days, error, retrySeconds}. A failed read keeps what was read before.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_marketplace_usage_read_apply(jsonb) RETURNS void
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                UPDATE __SCHEMA__.marketplace_subscriptions m SET
                    usage_days = COALESCE($1->'days', m.usage_days),
                    usage_billed = COALESCE(($1->>'billed')::boolean, m.usage_billed),
                    usage_read_at = CASE WHEN $1->>'error' IS NULL THEN clock_timestamp() ELSE m.usage_read_at END,
                    usage_read_error = left($1->>'error', 100),
                    usage_read_due = clock_timestamp() + CASE
                        WHEN $1->>'error' IS NOT NULL THEN make_interval(secs => ($1->>'retrySeconds')::integer)
                        WHEN m.state = 'unsubscribed' THEN interval '1 day' ELSE interval '1 hour' END
                    WHERE m.subscription_id = $1->>'subscriptionId';
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_marketplace_usage_read_apply(jsonb) FROM PUBLIC;

        -- Reported usage and events older than 400 days. Unreported usage is never removed.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_marketplace_purge() RETURNS void
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DELETE FROM __SCHEMA__.marketplace_usage u USING __SCHEMA__.marketplace_usage_batches b
                WHERE u.batch_id = b.id AND b.reported_at < clock_timestamp() - interval '400 days';
            DELETE FROM __SCHEMA__.marketplace_usage_batches b WHERE b.reported_at < clock_timestamp() - interval '400 days'
                AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.marketplace_usage u WHERE u.batch_id = b.id);
            DELETE FROM __SCHEMA__.marketplace_events e WHERE e.received_at < clock_timestamp() - interval '400 days';
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_marketplace_purge() FROM PUBLIC;

        -- tenant, principal, from, recipients. As migration 064, with 9 when the subscription is not active.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_submit_admission(uuid, uuid, text, text[]) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE sender record; selected smallint; instant timestamptz := clock_timestamp();
            BEGIN
                SELECT * INTO sender FROM __SCHEMA__.rystem_submit_sender($1, $2, $3);
                IF NOT FOUND THEN RETURN 1; END IF;
                IF EXISTS (SELECT 1 FROM __SCHEMA__.marketplace_subscriptions m
                        WHERE m.tenant_id = $1 AND m.state <> 'active') THEN RETURN 9; END IF;
                SELECT c.selected_kind INTO selected FROM __SCHEMA__.email_transport_configurations c
                    LEFT JOIN __SCHEMA__.email_transport_policies p ON p.tenant_id = c.tenant_id
                    WHERE c.tenant_id = $1 AND (c.selected_kind = 1 AND COALESCE(p.allow_platform_relay, true)
                        OR c.selected_kind = 2 AND COALESCE(p.allow_tenant_relay, true) AND c.relay_secret IS NOT NULL
                        OR c.selected_kind = 3 AND __SCHEMA__.rystem_direct_allowed($1));
                IF NOT FOUND THEN RETURN 6; END IF;
                IF selected = 3 AND NOT __SCHEMA__.rystem_direct_domain_ready($1, sender.domain_id) THEN RETURN 7; END IF;
                IF EXISTS (SELECT 1 FROM __SCHEMA__.email_bounce_holds h WHERE h.tenant_id = $1) THEN RETURN 3; END IF;
                IF EXISTS (SELECT 1 FROM __SCHEMA__.email_recipient_suppressions s WHERE s.tenant_id = $1
                        AND s.address = ANY(ARRAY(SELECT lower(v.address COLLATE "C") FROM unnest($4) v(address))))
                    THEN RETURN 2; END IF;
                IF (SELECT count(*) FROM __SCHEMA__.email_outbox e WHERE e.tenant_id = $1 AND e.principal_id = $2
                            AND e.created_at > instant - interval '1 minute') >= 30
                    OR (SELECT COALESCE(sum(cardinality(e.recipients)), 0) FROM __SCHEMA__.email_outbox e
                            WHERE e.tenant_id = $1 AND e.principal_id = $2 AND e.created_at > instant - interval '24 hours')
                        + greatest(cardinality($4), 1) > 1000 THEN RETURN 4; END IF;
                IF (SELECT count(*) FROM __SCHEMA__.email_outbox e
                            WHERE e.tenant_id = $1 AND e.state IN ('pending', 'leased', 'handing_off')) >= 10000
                    OR EXISTS (SELECT 1 FROM __SCHEMA__.email_send_tenant_budget b WHERE b.tenant_id = $1
                            AND b.started_at > instant - interval '1 minute' AND b.attempts >= 200) THEN RETURN 5; END IF;
                RETURN 0;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_submit_admission(uuid, uuid, text, text[]) FROM PUBLIC;

        -- As migration 063, with 3 (disabled) for an unsubscribed organization.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_resolve(text)
            RETURNS TABLE (status integer, tenant uuid, mailboxes uuid[])
            LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE local_part text; domain_part text; base text; box uuid; group_id uuid; released boolean;
                domain_row record; candidate text;
            BEGIN
                status := 2;
                IF $1 IS NULL OR length($1) > 254 OR $1 <> lower($1) OR array_length(string_to_array($1, '@'), 1) IS DISTINCT FROM 2
                    THEN RETURN NEXT; RETURN; END IF;
                local_part := split_part($1, '@', 1); domain_part := split_part($1, '@', 2);
                SELECT i.tenant_id, i.postmaster_mailbox_id, i.catch_all_mailbox_id, d.enabled, d.claimed, d.retired,
                        d.last_verified_at, t.active
                    INTO domain_row FROM __SCHEMA__.mail_inbound_domains i
                    JOIN __SCHEMA__.email_domains d ON d.tenant_id = i.tenant_id AND d.id = i.domain_id
                    JOIN __SCHEMA__.tenants t ON t.id = i.tenant_id
                    WHERE i.name = domain_part AND i.state = 2;
                IF NOT FOUND OR NOT domain_row.enabled OR domain_row.retired OR NOT domain_row.claimed
                    THEN status := 1; RETURN NEXT; RETURN; END IF;
                tenant := domain_row.tenant_id;
                -- A cancelled subscription takes no new mail; what arrived is kept (013).
                IF EXISTS (SELECT 1 FROM __SCHEMA__.marketplace_subscriptions m
                        WHERE m.tenant_id = domain_row.tenant_id AND m.state = 'unsubscribed')
                    THEN status := 3; RETURN NEXT; RETURN; END IF;
                IF NOT domain_row.active OR domain_row.last_verified_at IS NULL
                        OR domain_row.last_verified_at < clock_timestamp() - interval '72 hours'
                    THEN status := 5; RETURN NEXT; RETURN; END IF;
                base := CASE WHEN position('+' in local_part) > 1 THEN split_part(local_part, '+', 1) || '@' || domain_part END;
                FOREACH candidate IN ARRAY ARRAY[$1, base] LOOP
                    CONTINUE WHEN candidate IS NULL;
                    SELECT a.mailbox_id, a.alias_id, a.released_at IS NOT NULL INTO box, group_id, released
                        FROM __SCHEMA__.mail_addresses a WHERE a.address = candidate AND a.tenant_id = tenant;
                    IF FOUND THEN
                        -- A deleted address is refused, not handed to someone else.
                        IF released THEN
                            IF box IS NULL AND group_id IS NULL AND EXISTS (SELECT 1 FROM __SCHEMA__.mail_addresses a
                                    WHERE a.address = candidate AND a.released_at > clock_timestamp() - interval '720 hours') THEN
                                status := 3; RETURN NEXT; RETURN;
                            END IF;
                        ELSE
                            EXIT;
                        END IF;
                    END IF;
                    IF candidate = $1 AND local_part IN ('postmaster', 'abuse') THEN
                        box := domain_row.postmaster_mailbox_id; EXIT;
                    END IF;
                END LOOP;
                IF box IS NULL AND group_id IS NULL AND split_part(local_part, '+', 1) IN ('postmaster', 'abuse') THEN
                    box := domain_row.postmaster_mailbox_id;
                END IF;
                IF box IS NULL AND group_id IS NULL THEN box := domain_row.catch_all_mailbox_id; END IF;
                IF box IS NULL AND group_id IS NULL THEN status := 2; RETURN NEXT; RETURN; END IF;
                SELECT array_agg(m.id ORDER BY m.id),
                        bool_and(m.used_bytes >= m.quota_bytes OR m.message_count >= m.quota_messages)
                    INTO mailboxes, released
                    FROM __SCHEMA__.mail_mailboxes m
                    WHERE m.tenant_id = tenant AND m.enabled AND m.deleted_at IS NULL AND (m.id = box
                        OR EXISTS (SELECT 1 FROM __SCHEMA__.mail_aliases l
                            JOIN __SCHEMA__.mail_alias_targets x ON x.tenant_id = l.tenant_id AND x.alias_id = l.id
                            WHERE l.tenant_id = tenant AND l.id = group_id AND l.enabled AND x.mailbox_id = m.id));
                status := CASE WHEN mailboxes IS NULL THEN 3 WHEN released THEN 4 ELSE 0 END;
                RETURN NEXT;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_mail_resolve(text) FROM PUBLIC;

        -- Accounts of Microsoft Entra ID sign in with it alone: the functions of the password sign-in, as last defined,
        -- leave them out or set no password for them.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_find_username(uuid, text) RETURNS TABLE (tenant_id uuid, id uuid, username text, password_hash text, must_change_password boolean, version bigint, is_bootstrap boolean)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT a.tenant_id, a.id, a.username, a.password_hash, a.must_change_password, a.version, a.is_bootstrap FROM __SCHEMA__.administrators a JOIN __SCHEMA__.tenants t ON t.id = a.tenant_id
            WHERE a.tenant_id = $1 AND a.username = $2 AND a.enabled AND t.active AND a.entra_object_id IS NULL
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_find_username(uuid, text) FROM PUBLIC;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_find_session(bytea) RETURNS TABLE (tenant_id uuid, id uuid, username text, password_hash text, must_change_password boolean, version bigint, is_bootstrap boolean, mfa_verified boolean)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT a.tenant_id, a.id, a.username, CASE WHEN a.entra_object_id IS NULL THEN '' ELSE '!entra' END, a.must_change_password, a.version, a.is_bootstrap, s.mfa_verified
            FROM __SCHEMA__.admin_sessions s JOIN __SCHEMA__.administrators a
                ON a.tenant_id = s.tenant_id AND a.id = s.administrator_id AND a.version = s.credential_version
            JOIN __SCHEMA__.tenants t ON t.id = a.tenant_id
            WHERE s.token_digest = $1 AND s.expires_at > now() AND a.enabled AND t.active
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_find_session(bytea) FROM PUBLIC;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_replace_password(uuid, uuid, bigint, text) RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                PERFORM t.id FROM __SCHEMA__.tenants t WHERE t.id = $1 AND t.active FOR SHARE;
                IF NOT FOUND THEN RETURN false; END IF;
                UPDATE __SCHEMA__.administrators SET password_hash = $4, must_change_password = false, version = version + 1
                WHERE tenant_id = $1 AND id = $2 AND version = $3 AND enabled AND entra_object_id IS NULL;
                IF NOT FOUND THEN RETURN false; END IF;
                INSERT INTO __SCHEMA__.administrator_audit(id, tenant_id, actor_administrator_id, target_administrator_id, action)
                VALUES (gen_random_uuid(), $1, $2, $2, 'administrator.password_changed');
                RETURN true;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_replace_password(uuid, uuid, bigint, text) FROM PUBLIC;

        -- As migration 045, with 3 when no password is given for an account that needs one.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_reset_password(uuid, uuid, bigint, uuid, text) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE platform boolean; external boolean;
            BEGIN
                -- Same lock order as membership changes. Sign-in takes the tenant row too.
                PERFORM t.id FROM __SCHEMA__.tenants t WHERE t.id = $1 AND t.active FOR UPDATE;
                IF NOT FOUND THEN RETURN 1; END IF;
                PERFORM a.id FROM __SCHEMA__.administrators a
                WHERE a.tenant_id = $1 AND a.id = $2 AND a.version = $3 AND a.enabled AND NOT a.must_change_password FOR UPDATE;
                IF NOT FOUND THEN RETURN 1; END IF;
                SELECT a.is_bootstrap, a.entra_object_id IS NOT NULL INTO platform, external FROM __SCHEMA__.administrators a WHERE a.tenant_id = $1 AND a.id = $4 FOR UPDATE;
                IF NOT FOUND THEN RETURN 2; END IF;
                IF platform OR $4 = $2 THEN RETURN 1; END IF;
                IF $5 = '!entra' AND NOT external THEN RETURN 3; END IF;
                UPDATE __SCHEMA__.administrators SET password_hash = CASE WHEN external THEN '!entra' ELSE $5 END,
                    must_change_password = NOT external, version = version + 1
                WHERE tenant_id = $1 AND id = $4;
                DELETE FROM __SCHEMA__.admin_sessions WHERE tenant_id = $1 AND administrator_id = $4;
                DELETE FROM __SCHEMA__.admin_recovery_codes WHERE tenant_id = $1 AND administrator_id = $4;
                DELETE FROM __SCHEMA__.admin_mfa WHERE tenant_id = $1 AND administrator_id = $4;
                INSERT INTO __SCHEMA__.administrator_audit(id, tenant_id, actor_administrator_id, target_administrator_id, action)
                VALUES (gen_random_uuid(), $1, $2, $4, 'administrator.password_reset');
                RETURN 0;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_reset_password(uuid, uuid, bigint, uuid, text) FROM PUBLIC;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_recover_administrator(uuid, text, text, text)
            RETURNS TABLE (recovered_tenant uuid, recovered_administrator uuid)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE organization uuid := $1; target uuid; account text;
            BEGIN
                IF organization IS NULL THEN
                    SELECT a.tenant_id INTO organization FROM __SCHEMA__.administrators a WHERE a.is_bootstrap AND a.username = $2;
                END IF;
                PERFORM t.id FROM __SCHEMA__.tenants t WHERE t.id = organization AND t.active FOR UPDATE;
                IF NOT FOUND THEN RETURN; END IF;
                SELECT a.id INTO target FROM __SCHEMA__.administrators a
                WHERE a.tenant_id = organization AND a.username = $2 FOR UPDATE;
                IF NOT FOUND THEN RETURN; END IF;
                UPDATE __SCHEMA__.administrators a
                SET password_hash = CASE WHEN a.entra_object_id IS NULL THEN $3 ELSE a.password_hash END,
                    must_change_password = a.entra_object_id IS NULL, enabled = true, version = a.version + 1
                WHERE a.tenant_id = organization AND a.id = target;
                DELETE FROM __SCHEMA__.admin_sessions s WHERE s.tenant_id = organization AND s.administrator_id = target;
                DELETE FROM __SCHEMA__.admin_devices d WHERE d.tenant_id = organization AND d.administrator_id = target;
                DELETE FROM __SCHEMA__.admin_recovery_codes c WHERE c.tenant_id = organization AND c.administrator_id = target;
                DELETE FROM __SCHEMA__.admin_mfa m WHERE m.tenant_id = organization AND m.administrator_id = target;
                account := replace(target::text, '-', '');
                DELETE FROM __SCHEMA__.admin_attempt_windows w
                WHERE w.bucket IN ('password:' || account, 'code:' || account, 'login-account:' || account, 'unknown-account:' || $4)
                    OR w.bucket LIKE 'login:' || account || ':%' OR w.bucket LIKE 'unknown:%:' || $4;
                INSERT INTO __SCHEMA__.administrator_audit(id, tenant_id, actor_administrator_id, target_administrator_id, action)
                VALUES (gen_random_uuid(), organization, target, target, 'administrator.recovered');
                RETURN QUERY SELECT organization, target;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_recover_administrator(uuid, text, text, text) FROM PUBLIC;

        -- Entra tenant, object. The accounts of one proved identity, before any organization is chosen.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_entra_accounts(uuid, uuid)
            RETURNS TABLE (organization uuid, administrator uuid, name text)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT a.tenant_id, a.id, t.name FROM __SCHEMA__.administrators a
            JOIN __SCHEMA__.tenants t ON t.id = a.tenant_id
            WHERE a.entra_tenant_id = $1 AND a.entra_object_id = $2 AND a.enabled AND t.active
            ORDER BY t.name, t.id LIMIT 50
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_entra_accounts(uuid, uuid) FROM PUBLIC;

        -- actor organization, actor, credential version. Every subscription for the platform operator, with what is
        -- stuck; nothing unless the actor is the operator now.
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
                                WHERE b.tenant_id = m.tenant_id AND b.reported_at IS NULL) q
                        GROUP BY q.meter) p) AS pending,
                    (SELECT b.error FROM __SCHEMA__.marketplace_usage_batches b
                        WHERE b.tenant_id = m.tenant_id AND b.reported_at IS NULL AND b.error IS NOT NULL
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
