namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration073
{
    internal const string Sql = """
        -- Sending limits and the pause for abuse (015, ADR 0278). Everything is counted in recipients.

        -- The operator's defaults: one row.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_sending_settings (
            singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
            starting_per_hour integer NOT NULL DEFAULT 100 CHECK (starting_per_hour BETWEEN 1 AND 1000000),
            starting_per_day integer NOT NULL DEFAULT 500 CHECK (starting_per_day BETWEEN 1 AND 10000000),
            standard_per_hour integer NOT NULL DEFAULT 2000 CHECK (standard_per_hour BETWEEN 1 AND 1000000),
            standard_per_day integer NOT NULL DEFAULT 10000 CHECK (standard_per_day BETWEEN 1 AND 10000000),
            per_message integer NOT NULL DEFAULT 20 CHECK (per_message BETWEEN 1 AND 20),
            auto_pause boolean NOT NULL DEFAULT true,
            window_hours integer NOT NULL DEFAULT 24 CHECK (window_hours BETWEEN 1 AND 168),
            minimum_sample integer NOT NULL DEFAULT 100 CHECK (minimum_sample BETWEEN 20 AND 1000000),
            minimum_hard integer NOT NULL DEFAULT 20 CHECK (minimum_hard >= 5),
            hard_percent integer NOT NULL DEFAULT 10 CHECK (hard_percent BETWEEN 2 AND 100),
            version bigint NOT NULL DEFAULT 0,
            CHECK (starting_per_day >= starting_per_hour),
            CHECK (standard_per_day >= standard_per_hour),
            CHECK (minimum_hard <= minimum_sample)
        );
        INSERT INTO __SCHEMA__.email_sending_settings DEFAULT VALUES ON CONFLICT DO NOTHING;

        -- One row for each organization: its level and own figures, and its pause.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_sending_controls (
            tenant_id uuid PRIMARY KEY REFERENCES __SCHEMA__.tenants(id) ON DELETE CASCADE,
            standard boolean NOT NULL DEFAULT false,
            per_hour integer CHECK (per_hour BETWEEN 1 AND 1000000),
            per_day integer CHECK (per_day BETWEEN 1 AND 10000000),
            paused_at timestamptz,
            pause_automatic boolean,
            pause_reason text CHECK (length(pause_reason) BETWEEN 1 AND 500),
            pause_sample integer,
            pause_hard integer,
            announced boolean NOT NULL DEFAULT true,
            -- Answers before this are not counted again.
            evaluate_from timestamptz NOT NULL DEFAULT '-infinity',
            version bigint NOT NULL DEFAULT 0,
            CHECK ((paused_at IS NULL) = (pause_automatic IS NULL))
        );
        CREATE INDEX IF NOT EXISTS email_sending_controls_unannounced
            ON __SCHEMA__.email_sending_controls(tenant_id) WHERE NOT announced;

        -- Accepted recipients by minute. No foreign key: the acceptance takes no further lock.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_sending_usage (
            tenant_id uuid NOT NULL,
            minute timestamptz NOT NULL,
            recipients integer NOT NULL CHECK (recipients > 0),
            PRIMARY KEY (tenant_id, minute)
        );

        -- Answered recipients and permanent address failures by hour of the answer.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_sending_outcomes (
            tenant_id uuid NOT NULL,
            hour timestamptz NOT NULL,
            sample integer NOT NULL CHECK (sample >= 0),
            hard integer NOT NULL CHECK (hard >= 0),
            PRIMARY KEY (tenant_id, hour)
        );

        -- What happened and who did it: pauses, releases, changed limits and changed defaults.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_sending_events (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            tenant_id uuid,
            at timestamptz NOT NULL DEFAULT clock_timestamp(),
            action text NOT NULL CHECK (action IN ('paused','paused_automatically','released','limits','settings')),
            actor_tenant_id uuid,
            actor_id uuid,
            reason text CHECK (length(reason) <= 500),
            details jsonb
        );
        CREATE INDEX IF NOT EXISTS email_sending_events_tenant ON __SCHEMA__.email_sending_events(tenant_id, id DESC);

        REVOKE ALL ON __SCHEMA__.email_sending_settings, __SCHEMA__.email_sending_controls,
            __SCHEMA__.email_sending_usage, __SCHEMA__.email_sending_outcomes, __SCHEMA__.email_sending_events
            FROM PUBLIC;

        -- Organizations that already send are standard. Only those without a row: run again, nothing changes.
        INSERT INTO __SCHEMA__.email_sending_controls(tenant_id, standard)
            SELECT t.id, true FROM __SCHEMA__.tenants t
            WHERE NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_sending_controls)
            ON CONFLICT DO NOTHING;

        -- Every organization created from now on starts small; the platform's own does not.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_sending_organization() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF TG_TABLE_NAME = 'tenants' THEN
                    INSERT INTO __SCHEMA__.email_sending_controls(tenant_id) VALUES (NEW.id) ON CONFLICT DO NOTHING;
                ELSE
                    INSERT INTO __SCHEMA__.email_sending_controls(tenant_id, standard) VALUES (NEW.tenant_id, true)
                        ON CONFLICT (tenant_id) DO UPDATE SET standard = true;
                END IF;
                RETURN NULL;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_sending_organization() FROM PUBLIC;
        DROP TRIGGER IF EXISTS tenants_sending ON __SCHEMA__.tenants;
        CREATE TRIGGER tenants_sending AFTER INSERT ON __SCHEMA__.tenants
            FOR EACH ROW EXECUTE FUNCTION __SCHEMA__.rystem_sending_organization();
        DROP TRIGGER IF EXISTS administrators_sending ON __SCHEMA__.administrators;
        CREATE TRIGGER administrators_sending AFTER INSERT ON __SCHEMA__.administrators
            FOR EACH ROW WHEN (NEW.is_bootstrap) EXECUTE FUNCTION __SCHEMA__.rystem_sending_organization();

        ALTER TABLE __SCHEMA__.email_recipient_bounces
            ADD COLUMN IF NOT EXISTS unknown_mailbox boolean NOT NULL DEFAULT false;

        -- organization. The figures in force for it.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_sending_limits(uuid)
            RETURNS TABLE (per_hour integer, per_day integer, per_message integer)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT COALESCE(c.per_hour, CASE WHEN c.standard THEN s.standard_per_hour ELSE s.starting_per_hour END),
                COALESCE(c.per_day, CASE WHEN c.standard THEN s.standard_per_day ELSE s.starting_per_day END),
                s.per_message
            FROM __SCHEMA__.email_sending_settings s
            LEFT JOIN __SCHEMA__.email_sending_controls c ON c.tenant_id = $1
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_sending_limits(uuid) FROM PUBLIC;

        -- organization, now. Accepted recipients of the last hour and of the last 24. A minute leaves a window only
        -- when all of it is older than the window.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_sending_used(uuid, timestamptz)
            RETURNS TABLE (last_hour bigint, last_day bigint)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT COALESCE(sum(u.recipients) FILTER (WHERE u.minute > $2 - interval '61 minutes'), 0),
                COALESCE(sum(u.recipients), 0)
            FROM __SCHEMA__.email_sending_usage u WHERE u.tenant_id = $1 AND u.minute > $2 - interval '1441 minutes'
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_sending_used(uuid, timestamptz) FROM PUBLIC;

        -- organization, recipients of the message, recipients that must fit the windows.
        -- 0 fits, 1 paused, 2 the hour or the day is used up, 3 more than a message may have. Nothing is written.
        -- VOLATILE: asked again under a lock, it sees what committed meanwhile.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_sending_verdict(uuid, integer, integer)
            RETURNS TABLE (verdict integer, allowed integer, span text, retry_seconds integer)
            LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE figures record; used record; instant timestamptz := clock_timestamp(); most integer;
            BEGIN
                IF EXISTS (SELECT 1 FROM __SCHEMA__.email_sending_controls c
                        WHERE c.tenant_id = $1 AND c.paused_at IS NOT NULL) THEN
                    RETURN QUERY SELECT 1, NULL::integer, NULL::text, NULL::integer;
                    RETURN;
                END IF;
                SELECT * INTO figures FROM __SCHEMA__.rystem_sending_limits($1);
                most := least(figures.per_message, figures.per_hour, figures.per_day);
                IF $2 > most THEN
                    RETURN QUERY SELECT 3, most, NULL::text, NULL::integer;
                    RETURN;
                END IF;
                SELECT * INTO used FROM __SCHEMA__.rystem_sending_used($1, instant);
                IF used.last_hour + $3 <= figures.per_hour AND used.last_day + $3 <= figures.per_day THEN
                    RETURN QUERY SELECT 0, NULL::integer, NULL::text, NULL::integer;
                    RETURN;
                END IF;
                -- For each window that is full: when enough of its oldest recipients have left it. The longer counts.
                RETURN QUERY
                    SELECT 2, w.capacity, w.label, greatest(ceil(extract(epoch FROM f.leaves - instant))::integer, 1)
                    FROM (VALUES ('hour', figures.per_hour, used.last_hour, interval '61 minutes'),
                            ('day', figures.per_day, used.last_day, interval '1441 minutes'))
                        AS w(label, capacity, taken, width)
                    CROSS JOIN LATERAL (SELECT min(r.minute) + w.width AS leaves FROM (
                            SELECT u.minute, sum(u.recipients) OVER (ORDER BY u.minute) AS total
                            FROM __SCHEMA__.email_sending_usage u
                            WHERE u.tenant_id = $1 AND u.minute > instant - w.width) r
                        WHERE r.total >= w.taken + $3 - w.capacity) f
                    WHERE w.taken + $3 > w.capacity
                    ORDER BY f.leaves DESC LIMIT 1;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_sending_verdict(uuid, integer, integer) FROM PUBLIC;

        -- Every accepted message passes here, whatever accepted it, in the transaction of the acceptance.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_sending_throttle() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE answer record; spent integer := cardinality(NEW.recipients); instant timestamptz := clock_timestamp();
            BEGIN
                -- Acceptances hold this lock already; without it two could each take the last room.
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = NEW.tenant_id FOR UPDATE;
                SELECT * INTO answer FROM __SCHEMA__.rystem_sending_verdict(NEW.tenant_id, spent, spent);
                IF answer.verdict = 1 THEN
                    RAISE EXCEPTION 'sending is paused' USING ERRCODE = 'RY423';
                END IF;
                IF answer.verdict = 2 THEN
                    RAISE EXCEPTION 'sending limit reached' USING ERRCODE = 'RY429',
                        HINT = answer.span || ':' || answer.retry_seconds || ':' || answer.allowed;
                END IF;
                IF answer.verdict = 3 THEN
                    RAISE EXCEPTION 'too many recipients' USING ERRCODE = 'RY422', HINT = answer.allowed::text;
                END IF;
                INSERT INTO __SCHEMA__.email_sending_usage AS u (tenant_id, minute, recipients)
                    VALUES (NEW.tenant_id, date_trunc('minute', instant), spent)
                    ON CONFLICT (tenant_id, minute) DO UPDATE SET recipients = u.recipients + EXCLUDED.recipients;
                DELETE FROM __SCHEMA__.email_sending_usage u
                    WHERE u.tenant_id = NEW.tenant_id AND u.minute < instant - interval '25 hours';
                RETURN NULL;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_sending_throttle() FROM PUBLIC;
        DROP TRIGGER IF EXISTS email_outbox_throttle ON __SCHEMA__.email_outbox;
        CREATE TRIGGER email_outbox_throttle AFTER INSERT ON __SCHEMA__.email_outbox
            FOR EACH ROW WHEN (NEW.recipients IS NOT NULL) EXECUTE FUNCTION __SCHEMA__.rystem_sending_throttle();

        -- As migration 072, with 11 paused, 12 the hour or the day used up and 13 too many recipients.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_submit_admission(uuid, uuid, text, text[]) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE sender record; selected smallint; instant timestamptz := clock_timestamp(); sending integer;
            BEGIN
                SELECT * INTO sender FROM __SCHEMA__.rystem_submit_sender($1, $2, $3);
                IF NOT FOUND THEN RETURN 1; END IF;
                IF EXISTS (SELECT 1 FROM __SCHEMA__.email_senders s JOIN __SCHEMA__.organization_services v
                        ON v.tenant_id = s.tenant_id AND v.id = s.service_id
                        WHERE s.tenant_id = $1 AND s.id = sender.sender_id AND v.archived_at IS NOT NULL) THEN RETURN 10; END IF;
                IF EXISTS (SELECT 1 FROM __SCHEMA__.marketplace_subscriptions m
                        WHERE m.tenant_id = $1 AND m.state <> 'active') THEN RETURN 9; END IF;
                -- The windows are asked whether anything is left: a message that does not fit is refused whole when
                -- it is queued, never some of its recipients.
                SELECT a.verdict INTO sending
                    FROM __SCHEMA__.rystem_sending_verdict($1, greatest(cardinality($4), 1), 1) a;
                IF sending = 1 THEN RETURN 11; END IF;
                IF sending = 2 THEN RETURN 12; END IF;
                IF sending = 3 THEN RETURN 13; END IF;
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

        -- organization, recipients. 0, or 11 to 13 as above: whether a message of that many fits now. Asked before its
        -- content is scanned and stored.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_submit_fits(uuid, integer) RETURNS integer
            LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT CASE a.verdict WHEN 0 THEN 0 WHEN 1 THEN 11 WHEN 2 THEN 12 ELSE 13 END
            FROM __SCHEMA__.rystem_sending_verdict($1, $2, $2) a
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_submit_fits(uuid, integer) FROM PUBLIC;

        -- organization. Mail waiting to be sent leaves the range the claim reads, and expires as it would have.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_sending_hold(uuid) RETURNS void
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            UPDATE __SCHEMA__.email_outbox_deliveries d SET next_attempt_at = d.expires_at
                WHERE d.tenant_id = $1 AND d.state = 'pending' AND d.next_attempt_at < d.expires_at
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_sending_hold(uuid) FROM PUBLIC;

        -- organization. Answered recipients and permanent address failures within the window.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_sending_failures(uuid)
            RETURNS TABLE (answered bigint, failed bigint)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT COALESCE(sum(o.sample), 0), COALESCE(sum(o.hard), 0)
            FROM __SCHEMA__.email_sending_outcomes o CROSS JOIN __SCHEMA__.email_sending_settings s
            WHERE o.tenant_id = $1 AND o.hour > date_bin('1 hour',
                clock_timestamp() - make_interval(hours => s.window_hours), timestamptz '2000-01-01 00:00:00Z')
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_sending_failures(uuid) FROM PUBLIC;

        -- organization, when the recipients were answered, how many, how many of them permanent address failures.
        -- Pauses in the same transaction: no worker has to run, and replicas cannot disagree.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_sending_count(uuid, timestamptz, integer, integer) RETURNS void
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE settings __SCHEMA__.email_sending_settings%ROWTYPE; control __SCHEMA__.email_sending_controls%ROWTYPE;
                instant timestamptz := clock_timestamp(); epoch timestamptz := timestamptz '2000-01-01 00:00:00Z';
                totals record;
            BEGIN
                -- Locked first, so that answers recorded at once see each other and pause once.
                SELECT * INTO control FROM __SCHEMA__.email_sending_controls c WHERE c.tenant_id = $1 FOR UPDATE;
                IF NOT FOUND OR $2 < control.evaluate_from THEN RETURN; END IF;
                SELECT * INTO settings FROM __SCHEMA__.email_sending_settings;
                DELETE FROM __SCHEMA__.email_sending_outcomes o
                    WHERE o.tenant_id = $1 AND o.hour < instant - interval '169 hours';
                IF date_bin('1 hour', $2, epoch)
                    <= date_bin('1 hour', instant - make_interval(hours => settings.window_hours), epoch) THEN RETURN; END IF;
                INSERT INTO __SCHEMA__.email_sending_outcomes AS o (tenant_id, hour, sample, hard)
                    VALUES ($1, date_bin('1 hour', $2, epoch), $3, $4)
                    ON CONFLICT (tenant_id, hour)
                    DO UPDATE SET sample = o.sample + EXCLUDED.sample, hard = o.hard + EXCLUDED.hard;
                IF control.paused_at IS NOT NULL OR NOT settings.auto_pause THEN RETURN; END IF;
                SELECT * INTO totals FROM __SCHEMA__.rystem_sending_failures($1);
                IF totals.answered < settings.minimum_sample OR totals.failed < settings.minimum_hard
                    OR totals.failed * 100 < settings.hard_percent * totals.answered THEN RETURN; END IF;
                UPDATE __SCHEMA__.email_sending_controls c SET paused_at = instant, pause_automatic = true,
                        pause_reason = NULL, pause_sample = totals.answered, pause_hard = totals.failed,
                        announced = false, version = c.version + 1
                    WHERE c.tenant_id = $1;
                INSERT INTO __SCHEMA__.email_sending_events(tenant_id, action, details) VALUES ($1, 'paused_automatically',
                    jsonb_build_object('answered', totals.answered, 'failures', totals.failed,
                        'windowHours', settings.window_hours));
                PERFORM __SCHEMA__.rystem_sending_hold($1);
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_sending_count(uuid, timestamptz, integer, integer) FROM PUBLIC;

        -- organization, address. Mail to a domain of its own says nothing about who it writes to.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_sending_own(uuid, text) RETURNS boolean
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT EXISTS (SELECT 1 FROM __SCHEMA__.email_domains x WHERE x.tenant_id = $1 AND x.claimed
                AND lower(x.name) = lower(split_part($2, '@', 2)))
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_sending_own(uuid, text) FROM PUBLIC;

        -- Only answers of a server about a mailbox: taken by the next one, or refused as unknown or disabled. 5.4.1 is
        -- such an answer only from the recipient's own server.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_sending_answers() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE item record;
            BEGIN
                FOR item IN
                    SELECT n.tenant_id AS tenant, count(*)::integer AS answered,
                            count(*) FILTER (WHERE n.state = 'rejected')::integer AS failed
                        FROM new_rows n
                        JOIN old_rows o ON o.tenant_id = n.tenant_id AND o.message_id = n.message_id
                            AND o.ordinal = n.ordinal
                        JOIN __SCHEMA__.email_outbox e ON e.tenant_id = n.tenant_id AND e.id = n.message_id
                        JOIN __SCHEMA__.email_outbox_deliveries d ON d.tenant_id = n.tenant_id
                            AND d.message_id = n.message_id AND d.id = n.delivery_id
                        -- A relay the organization runs itself answers what it likes: it could dilute the rate at will.
                        WHERE d.kind <> 2 AND o.state <> n.state AND (n.state = 'accepted' OR n.state = 'rejected'
                                AND (n.enhanced_status IN ('5.1.1', '5.1.3', '5.1.6', '5.2.1')
                                    OR n.enhanced_status = '5.4.1' AND d.kind = 3))
                            AND NOT __SCHEMA__.rystem_sending_own(n.tenant_id, e.recipients[n.ordinal])
                        GROUP BY n.tenant_id
                LOOP
                    PERFORM __SCHEMA__.rystem_sending_count(item.tenant, clock_timestamp(), item.answered, item.failed);
                END LOOP;
                RETURN NULL;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_sending_answers() FROM PUBLIC;
        DROP TRIGGER IF EXISTS email_outbox_recipient_answers ON __SCHEMA__.email_outbox_recipients;
        CREATE TRIGGER email_outbox_recipient_answers AFTER UPDATE ON __SCHEMA__.email_outbox_recipients
            REFERENCING OLD TABLE AS old_rows NEW TABLE AS new_rows
            FOR EACH STATEMENT EXECUTE FUNCTION __SCHEMA__.rystem_sending_answers();

        -- organization, message, recipient. A later report of an unknown mailbox, counted once, in the hour its
        -- recipient was answered. A handoff whose end nobody saw is answered by it.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_sending_unknown_mailbox(uuid, uuid, integer) RETURNS void
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE answer record;
            BEGIN
                UPDATE __SCHEMA__.email_recipient_bounces b SET unknown_mailbox = true
                    WHERE b.tenant_id = $1 AND b.message_id = $2 AND b.recipient_index = $3 AND NOT b.unknown_mailbox;
                IF NOT FOUND THEN RETURN; END IF;
                SELECT r.state, r.updated_at INTO answer FROM __SCHEMA__.email_outbox_recipients r
                    JOIN __SCHEMA__.email_outbox e ON e.tenant_id = r.tenant_id AND e.id = r.message_id
                    JOIN __SCHEMA__.email_outbox_deliveries d ON d.tenant_id = r.tenant_id
                        AND d.message_id = r.message_id AND d.id = r.delivery_id
                    WHERE r.tenant_id = $1 AND r.message_id = $2 AND r.ordinal = $3
                        AND r.state IN ('accepted', 'uncertain') AND d.kind <> 2
                        AND NOT __SCHEMA__.rystem_sending_own($1, e.recipients[r.ordinal]);
                IF NOT FOUND THEN RETURN; END IF;
                PERFORM __SCHEMA__.rystem_sending_count($1, answer.updated_at,
                    CASE WHEN answer.state = 'uncertain' THEN 1 ELSE 0 END, 1);
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_sending_unknown_mailbox(uuid, uuid, integer) FROM PUBLIC;

        -- As schema 48, and the unknown mailbox is counted.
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
            -- The private channel reports a bounce only for an unknown mailbox.
            IF $4=2 THEN PERFORM __SCHEMA__.rystem_sending_unknown_mailbox($1,$2,position); END IF;
            IF $4=2 AND __SCHEMA__.rystem_suppression_record($1,lower($3 COLLATE "C"),$2)=3 THEN RETURN 3; END IF;
            RETURN 1;
        END
        $function$;

        -- As schema 66, and the unknown mailbox is counted.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_feedback_record(uuid, text, text, boolean, integer)
            RETURNS integer LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE unit record; item __SCHEMA__.email_outbox%ROWTYPE; position integer; previous integer; handed integer;
                outcome integer := $5; unknown boolean;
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
                -- The address written to has no mailbox, which the automatic pause counts.
                unknown := outcome = 3;
                -- Every recipient of one relay transaction sees the same token, so among several none can have another
                -- one suppressed.
                IF EXISTS (SELECT 1 FROM __SCHEMA__.email_outbox_recipients r
                        JOIN __SCHEMA__.email_outbox_deliveries d ON d.tenant_id = r.tenant_id AND d.message_id = r.message_id
                            AND d.id = r.delivery_id
                        WHERE r.tenant_id = unit.tenant AND r.message_id = unit.message AND r.delivery_id = unit.unit
                            AND d.kind <> 3 GROUP BY d.id HAVING count(*) > 1) THEN
                    outcome := least(outcome, 2);
                    -- Any of them could also write about the others: together they count up to half of them.
                    unknown := unknown AND (SELECT count(*) FROM __SCHEMA__.email_recipient_bounces b
                        JOIN __SCHEMA__.email_outbox_recipients r ON r.tenant_id = b.tenant_id
                            AND r.message_id = b.message_id AND r.ordinal = b.recipient_index
                        WHERE r.tenant_id = unit.tenant AND r.message_id = unit.message AND r.delivery_id = unit.unit
                            AND b.unknown_mailbox) < (handed + 1) / 2;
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
                IF unknown THEN
                    PERFORM __SCHEMA__.rystem_sending_unknown_mailbox(unit.tenant, unit.message, position);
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

        -- As schema 61, and nothing of a paused organization is handed over, even when it was taken before the pause.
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
                IF EXISTS (SELECT 1 FROM __SCHEMA__.email_sending_controls c
                        WHERE c.tenant_id = $1 AND c.paused_at IS NOT NULL) THEN RETURN; END IF;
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
                IF unit.kind = 3 THEN
                    -- Still reserved, from an address that may still send, for a domain that is still ready.
                    IF EXISTS (SELECT 1 FROM __SCHEMA__.email_transport_policies p WHERE p.tenant_id = $1 AND p.direct_paused)
                        OR NOT __SCHEMA__.rystem_direct_domain_ready($1, item.domain_id) THEN RETURN; END IF;
                    UPDATE __SCHEMA__.email_direct_attempts x SET handed_off_at = clock_timestamp(),
                            expires_at = clock_timestamp() + interval '10 minutes'
                        WHERE x.lease_id = $4 AND x.tenant_id = $1 AND x.released_at IS NULL
                            AND x.expires_at > clock_timestamp()
                            AND __SCHEMA__.rystem_direct_address_usable(x.address_id, x.node);
                    IF NOT FOUND THEN RETURN; END IF;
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

        -- As schema 48, and nothing of a paused organization is claimed.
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
                        AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_sending_controls c
                            WHERE c.tenant_id = d.tenant_id AND c.paused_at IS NOT NULL)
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

        -- As schema 70, without the mail a pause holds: it is no work for an autoscaler.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_backlog(integer[]) RETURNS bigint
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
            SELECT count(*) FROM __SCHEMA__.email_outbox_deliveries d
            WHERE d.state = 'pending' AND d.kind = ANY($1) AND d.next_attempt_at <= clock_timestamp()
                AND d.expires_at > clock_timestamp()
                AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_sending_controls c
                    WHERE c.tenant_id = d.tenant_id AND c.paused_at IS NOT NULL)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_delivery_backlog(integer[]) FROM PUBLIC;

        -- seconds. Each automatic pause at least that old is given to one delivery host once, which writes the warning
        -- and the counter. A host without a metrics exporter asks only for those the others left.
        -- Dropped first: schema 74 widens its result, and this script must be able to run again over it.
        DROP FUNCTION IF EXISTS __SCHEMA__.rystem_delivery_sending_announce(integer);
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_sending_announce(integer)
            RETURNS TABLE (tenant_id uuid, sample integer, hard integer)
            LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            UPDATE __SCHEMA__.email_sending_controls c SET announced = true
                WHERE c.tenant_id IN (SELECT x.tenant_id FROM __SCHEMA__.email_sending_controls x
                    WHERE NOT x.announced AND x.paused_at <= clock_timestamp() - make_interval(secs => $1)
                    LIMIT 100 FOR UPDATE SKIP LOCKED)
                RETURNING c.tenant_id, c.pause_sample, c.pause_hard
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_delivery_sending_announce(integer) FROM PUBLIC;

        -- actor organization, actor, credential version. The organization's own limits, use and pause.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_admin_sending_view(uuid, uuid, bigint) RETURNS jsonb
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT jsonb_build_object(
                'level', CASE WHEN c.standard THEN 'standard' ELSE 'starting' END,
                'limits', jsonb_build_object('perHour', l.per_hour, 'perDay', l.per_day,
                    'perMessage', least(l.per_message, l.per_hour, l.per_day)),
                'used', jsonb_build_object('lastHour', u.last_hour, 'lastDay', u.last_day),
                'failures', jsonb_build_object('answered', f.answered, 'permanent', f.failed,
                    'windowHours', s.window_hours, 'minimumAnswered', s.minimum_sample,
                    'minimumFailures', s.minimum_hard, 'percent', s.hard_percent, 'automaticPause', s.auto_pause),
                'paused', CASE WHEN c.paused_at IS NOT NULL THEN jsonb_build_object('since', c.paused_at,
                    'automatic', c.pause_automatic, 'reason', c.pause_reason, 'answered', c.pause_sample,
                    'failures', c.pause_hard) END,
                -- Why a pause was released is the operator's own note.
                'history', (SELECT COALESCE(jsonb_agg(jsonb_build_object('at', h.at, 'action', h.action,
                        'reason', CASE WHEN h.action = 'paused' THEN h.reason END,
                        'answered', h.details->'answered', 'failures', h.details->'failures') ORDER BY h.id DESC),
                        '[]'::jsonb)
                    FROM (SELECT e.id, e.at, e.action, e.reason, e.details FROM __SCHEMA__.email_sending_events e
                        WHERE e.tenant_id = $1 AND e.action IN ('paused', 'paused_automatically', 'released')
                        ORDER BY e.id DESC LIMIT 20) h))
            FROM __SCHEMA__.email_sending_controls c
            CROSS JOIN __SCHEMA__.email_sending_settings s
            CROSS JOIN LATERAL __SCHEMA__.rystem_sending_limits($1) l
            CROSS JOIN LATERAL __SCHEMA__.rystem_sending_used($1, clock_timestamp()) u
            CROSS JOIN LATERAL __SCHEMA__.rystem_sending_failures($1) f
            WHERE c.tenant_id = $1 AND __SCHEMA__.rystem_transport_admin($1, $2, $3)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_admin_sending_view(uuid, uuid, bigint) FROM PUBLIC;

        -- actor organization, actor, credential version. Every organization, the paused ones first; nothing unless the
        -- actor is the operator now.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_sending_overview(uuid, uuid, bigint) RETURNS jsonb
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT jsonb_build_object(
                'settings', (SELECT jsonb_build_object('startingPerHour', s.starting_per_hour,
                        'startingPerDay', s.starting_per_day, 'standardPerHour', s.standard_per_hour,
                        'standardPerDay', s.standard_per_day, 'perMessage', s.per_message, 'autoPause', s.auto_pause,
                        'windowHours', s.window_hours, 'minimumSample', s.minimum_sample,
                        'minimumHard', s.minimum_hard, 'hardPercent', s.hard_percent, 'version', s.version)
                    FROM __SCHEMA__.email_sending_settings s),
                'organizations', (SELECT COALESCE(jsonb_agg(v.item ORDER BY v.position), '[]'::jsonb) FROM (
                    SELECT row_number() OVER (ORDER BY c.paused_at IS NULL, u.last_day DESC, t.name, t.id) AS position,
                        jsonb_build_object('organizationId', t.id, 'organizationName', t.name,
                            'level', CASE WHEN c.standard THEN 'standard' ELSE 'starting' END,
                            'perHour', l.per_hour, 'perDay', l.per_day,
                            'ownPerHour', c.per_hour, 'ownPerDay', c.per_day,
                            'used', jsonb_build_object('lastHour', u.last_hour, 'lastDay', u.last_day),
                            'failures', jsonb_build_object('answered', f.answered, 'permanent', f.failed),
                            'paused', CASE WHEN c.paused_at IS NOT NULL THEN jsonb_build_object('since', c.paused_at,
                                'automatic', c.pause_automatic, 'reason', c.pause_reason,
                                'answered', c.pause_sample, 'failures', c.pause_hard) END,
                            'version', c.version) AS item
                    FROM __SCHEMA__.email_sending_controls c
                    JOIN __SCHEMA__.tenants t ON t.id = c.tenant_id
                    CROSS JOIN LATERAL __SCHEMA__.rystem_sending_limits(c.tenant_id) l
                    CROSS JOIN LATERAL __SCHEMA__.rystem_sending_used(c.tenant_id, clock_timestamp()) u
                    CROSS JOIN LATERAL __SCHEMA__.rystem_sending_failures(c.tenant_id) f
                    ORDER BY position LIMIT 500) v),
                'history', (SELECT COALESCE(jsonb_agg(jsonb_build_object('at', h.at, 'action', h.action,
                        'organizationId', h.tenant_id, 'organizationName', h.name, 'by', h.username,
                        'reason', h.reason, 'details', h.details) ORDER BY h.id DESC), '[]'::jsonb)
                    FROM (SELECT e.id, e.at, e.action, e.tenant_id, t.name, a.username, e.reason, e.details
                        FROM __SCHEMA__.email_sending_events e
                        LEFT JOIN __SCHEMA__.tenants t ON t.id = e.tenant_id
                        LEFT JOIN __SCHEMA__.administrators a ON a.tenant_id = e.actor_tenant_id AND a.id = e.actor_id
                        ORDER BY e.id DESC LIMIT 100) h))
            WHERE __SCHEMA__.rystem_platform_admin($1, $2, $3)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_platform_sending_overview(uuid, uuid, bigint) FROM PUBLIC;

        -- Answers of the four changes: 0 forbidden, 1 done, 2 not in that state, 3 no such organization,
        -- 4 not a permitted value, 5 changed meanwhile. Every change is recorded with who made it.

        -- actor organization, actor, credential version, settings version, settings.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_sending_settings_save(uuid, uuid, bigint, bigint, jsonb)
            RETURNS integer LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF NOT __SCHEMA__.rystem_platform_admin($1, $2, $3) THEN RETURN 0; END IF;
                PERFORM 1 FROM __SCHEMA__.email_sending_settings s WHERE s.version = $4 FOR UPDATE;
                IF NOT FOUND THEN RETURN 5; END IF;
                BEGIN
                    UPDATE __SCHEMA__.email_sending_settings SET
                        starting_per_hour = ($5->>'startingPerHour')::integer,
                        starting_per_day = ($5->>'startingPerDay')::integer,
                        standard_per_hour = ($5->>'standardPerHour')::integer,
                        standard_per_day = ($5->>'standardPerDay')::integer,
                        per_message = ($5->>'perMessage')::integer,
                        auto_pause = ($5->>'autoPause')::boolean,
                        window_hours = ($5->>'windowHours')::integer,
                        minimum_sample = ($5->>'minimumSample')::integer,
                        minimum_hard = ($5->>'minimumHard')::integer,
                        hard_percent = ($5->>'hardPercent')::integer,
                        version = version + 1;
                EXCEPTION WHEN check_violation OR not_null_violation OR invalid_text_representation
                    OR numeric_value_out_of_range THEN RETURN 4;
                END;
                INSERT INTO __SCHEMA__.email_sending_events(action, actor_tenant_id, actor_id, details)
                    VALUES ('settings', $1, $2, $5);
                RETURN 1;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_platform_sending_settings_save(uuid, uuid, bigint, bigint, jsonb)
            FROM PUBLIC;

        -- actor organization, actor, credential version, organization, its version, standard level, own hour, own day.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_sending_limits_save(uuid, uuid, bigint, uuid, bigint,
            boolean, integer, integer) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF NOT __SCHEMA__.rystem_platform_admin($1, $2, $3) THEN RETURN 0; END IF;
                -- The organization first, as every writer of its rows does.
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $4 FOR UPDATE;
                IF NOT FOUND THEN RETURN 3; END IF;
                PERFORM 1 FROM __SCHEMA__.email_sending_controls c WHERE c.tenant_id = $4 AND c.version = $5 FOR UPDATE;
                IF NOT FOUND THEN RETURN 5; END IF;
                IF $6 IS NULL OR $7 IS NOT NULL AND $8 IS NOT NULL AND $8 < $7 THEN RETURN 4; END IF;
                BEGIN
                    UPDATE __SCHEMA__.email_sending_controls c SET standard = $6, per_hour = $7, per_day = $8,
                        version = c.version + 1 WHERE c.tenant_id = $4;
                EXCEPTION WHEN check_violation THEN RETURN 4;
                END;
                INSERT INTO __SCHEMA__.email_sending_events(tenant_id, action, actor_tenant_id, actor_id, details)
                    VALUES ($4, 'limits', $1, $2, jsonb_build_object('level',
                        CASE WHEN $6 THEN 'standard' ELSE 'starting' END, 'perHour', $7, 'perDay', $8));
                RETURN 1;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_platform_sending_limits_save(uuid, uuid, bigint, uuid, bigint, boolean,
            integer, integer) FROM PUBLIC;

        -- actor organization, actor, credential version, organization, its version, reason.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_sending_pause(uuid, uuid, bigint, uuid, bigint, text)
            RETURNS integer LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE control __SCHEMA__.email_sending_controls%ROWTYPE;
            BEGIN
                IF NOT __SCHEMA__.rystem_platform_admin($1, $2, $3) THEN RETURN 0; END IF;
                IF $6 IS NULL OR btrim($6) = '' OR length($6) > 500 OR $6 ~ '[[:cntrl:]]' THEN RETURN 4; END IF;
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $4 FOR UPDATE;
                IF NOT FOUND THEN RETURN 3; END IF;
                SELECT * INTO control FROM __SCHEMA__.email_sending_controls c WHERE c.tenant_id = $4 FOR UPDATE;
                IF control.version IS DISTINCT FROM $5 THEN RETURN 5; END IF;
                IF control.paused_at IS NOT NULL THEN RETURN 2; END IF;
                UPDATE __SCHEMA__.email_sending_controls c SET paused_at = clock_timestamp(), pause_automatic = false,
                    pause_reason = $6, pause_sample = NULL, pause_hard = NULL, announced = true, version = c.version + 1
                    WHERE c.tenant_id = $4;
                PERFORM __SCHEMA__.rystem_sending_hold($4);
                INSERT INTO __SCHEMA__.email_sending_events(tenant_id, action, actor_tenant_id, actor_id, reason)
                    VALUES ($4, 'paused', $1, $2, $6);
                RETURN 1;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_platform_sending_pause(uuid, uuid, bigint, uuid, bigint, text)
            FROM PUBLIC;

        -- As pause. What caused it is not counted again, and the held mail is due at once.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_sending_release(uuid, uuid, bigint, uuid, bigint, text)
            RETURNS integer LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE control __SCHEMA__.email_sending_controls%ROWTYPE;
            BEGIN
                IF NOT __SCHEMA__.rystem_platform_admin($1, $2, $3) THEN RETURN 0; END IF;
                IF $6 IS NULL OR btrim($6) = '' OR length($6) > 500 OR $6 ~ '[[:cntrl:]]' THEN RETURN 4; END IF;
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $4 FOR UPDATE;
                IF NOT FOUND THEN RETURN 3; END IF;
                SELECT * INTO control FROM __SCHEMA__.email_sending_controls c WHERE c.tenant_id = $4 FOR UPDATE;
                IF control.version IS DISTINCT FROM $5 THEN RETURN 5; END IF;
                IF control.paused_at IS NULL THEN RETURN 2; END IF;
                UPDATE __SCHEMA__.email_sending_controls c SET paused_at = NULL, pause_automatic = NULL,
                    pause_reason = NULL, pause_sample = NULL, pause_hard = NULL, announced = true,
                    evaluate_from = clock_timestamp(), version = c.version + 1
                    WHERE c.tenant_id = $4;
                DELETE FROM __SCHEMA__.email_sending_outcomes o WHERE o.tenant_id = $4;
                UPDATE __SCHEMA__.email_outbox_deliveries d SET next_attempt_at = clock_timestamp()
                    WHERE d.tenant_id = $4 AND d.state = 'pending' AND d.next_attempt_at > clock_timestamp();
                INSERT INTO __SCHEMA__.email_sending_events(tenant_id, action, actor_tenant_id, actor_id, reason)
                    VALUES ($4, 'released', $1, $2, $6);
                RETURN 1;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_platform_sending_release(uuid, uuid, bigint, uuid, bigint, text)
            FROM PUBLIC;
        """;
}
