namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration074
{
    internal const string Sql = """
        -- Spam complaints of mailbox providers (002-FR-052, ADR 0279).

        -- The providers the operator believes: "signing.domain" or "signing.domain reports@address". Nobody until
        -- listed. And the addresses, besides fbl@ the bounce host, their reports may be written to.
        ALTER TABLE __SCHEMA__.email_direct_settings
            ADD COLUMN IF NOT EXISTS feedback_providers text[] NOT NULL DEFAULT '{}'
                CHECK (cardinality(feedback_providers) <= 20),
            ADD COLUMN IF NOT EXISTS feedback_addresses text[] NOT NULL DEFAULT '{}'
                CHECK (cardinality(feedback_addresses) <= 20),
            ADD COLUMN IF NOT EXISTS feedback_version bigint NOT NULL DEFAULT 0;

        -- One row for each message and recipient complained about; 0 when the report does not say who it was.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_complaints (
            tenant_id uuid NOT NULL,
            message_id uuid NOT NULL,
            recipient_index smallint NOT NULL CHECK (recipient_index BETWEEN 0 AND 20),
            recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            provider text NOT NULL CHECK (length(provider) BETWEEN 1 AND 253),
            PRIMARY KEY (tenant_id, message_id, recipient_index),
            FOREIGN KEY (tenant_id, message_id) REFERENCES __SCHEMA__.email_outbox(tenant_id, id) ON DELETE CASCADE
        );
        REVOKE ALL ON __SCHEMA__.email_complaints FROM PUBLIC;

        ALTER TABLE __SCHEMA__.email_recipient_suppressions
            ADD COLUMN IF NOT EXISTS complaint boolean NOT NULL DEFAULT false;
        ALTER TABLE __SCHEMA__.email_bounce_overflow
            ADD COLUMN IF NOT EXISTS complaint boolean NOT NULL DEFAULT false;

        -- A complaint is rare and arrives days later, so it has its own window and threshold, per thousand.
        ALTER TABLE __SCHEMA__.email_sending_settings
            ADD COLUMN IF NOT EXISTS complaint_window_hours integer NOT NULL DEFAULT 168
                CHECK (complaint_window_hours BETWEEN 1 AND 168),
            ADD COLUMN IF NOT EXISTS minimum_complaints integer NOT NULL DEFAULT 5
                CHECK (minimum_complaints BETWEEN 2 AND 1000000),
            ADD COLUMN IF NOT EXISTS complaint_per_mille integer NOT NULL DEFAULT 3
                CHECK (complaint_per_mille BETWEEN 1 AND 100),
            -- Answers given before this have no answered recipients to compare a complaint with: an upgrade from
            -- schema 72 or earlier counted none.
            ADD COLUMN IF NOT EXISTS complaints_since timestamptz NOT NULL DEFAULT clock_timestamp();
        ALTER TABLE __SCHEMA__.email_sending_outcomes
            ADD COLUMN IF NOT EXISTS complaints integer NOT NULL DEFAULT 0 CHECK (complaints >= 0);
        ALTER TABLE __SCHEMA__.email_sending_controls ADD COLUMN IF NOT EXISTS pause_complaints integer;

        -- organization, lower-case address, message. As an unknown mailbox: never releasable by the organization, and
        -- kept aside when the list is full.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_suppression_complaint(uuid, text, uuid) RETURNS void
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                PERFORM __SCHEMA__.rystem_suppression_record($1, $2, $3);
                UPDATE __SCHEMA__.email_recipient_suppressions s SET complaint = true, release_allowed = false,
                        source_message_id = COALESCE(s.source_message_id, $3), revision = gen_random_uuid()
                    WHERE s.tenant_id = $1 AND s.address = $2 COLLATE "C" AND NOT s.complaint;
                UPDATE __SCHEMA__.email_bounce_overflow v SET complaint = true
                    WHERE v.tenant_id = $1 AND v.address = $2 COLLATE "C";
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_suppression_complaint(uuid, text, uuid) FROM PUBLIC;

        -- As schema 34, and a complaint stays one when its address is moved into the list.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_bounce_hold_reconcile(uuid,uuid,bigint,uuid)
        RETURNS TABLE (status integer,moved integer,remaining integer)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE hold __SCHEMA__.email_bounce_holds%ROWTYPE; evidence record;
            used integer; transferred integer:=0; outstanding integer;
        BEGIN
            IF $1 IS NULL OR $1 IS DISTINCT FROM NULLIF(current_setting('rystem.tenant_id',true),'')::uuid
                OR $2 IS NULL OR $3 IS NULL OR $3<0 THEN RETURN QUERY SELECT 0,0,0; RETURN; END IF;
            PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id=$1 AND t.active FOR UPDATE;
            IF NOT FOUND THEN RETURN QUERY SELECT 0,0,0; RETURN; END IF;
            PERFORM 1 FROM __SCHEMA__.administrators a WHERE a.tenant_id=$1 AND a.id=$2
                AND a.version=$3 AND a.enabled AND NOT a.must_change_password FOR UPDATE;
            IF NOT FOUND THEN RETURN QUERY SELECT 0,0,0; RETURN; END IF;
            SELECT * INTO hold FROM __SCHEMA__.email_bounce_holds h WHERE h.tenant_id=$1 AND h.revision=$4 FOR UPDATE;
            IF NOT FOUND THEN RETURN QUERY SELECT 3,0,0; RETURN; END IF;
            SELECT count(*)::integer INTO used FROM __SCHEMA__.email_recipient_suppressions s WHERE s.tenant_id=$1;
            FOR evidence IN SELECT v.address,v.source_message_id,v.complaint FROM __SCHEMA__.email_bounce_overflow v
                WHERE v.tenant_id=$1 ORDER BY v.address LIMIT 100 FOR UPDATE
            LOOP
                IF EXISTS (SELECT 1 FROM __SCHEMA__.email_recipient_suppressions s
                    WHERE s.tenant_id=$1 AND s.address=evidence.address COLLATE "C") THEN
                    UPDATE __SCHEMA__.email_recipient_suppressions s
                        SET source_message_id=COALESCE(s.source_message_id,evidence.source_message_id),
                            complaint=s.complaint OR evidence.complaint,release_allowed=false,revision=gen_random_uuid()
                        WHERE s.tenant_id=$1 AND s.address=evidence.address COLLATE "C"
                            AND (s.source_message_id IS NULL OR evidence.complaint AND NOT s.complaint);
                ELSIF used<10000 THEN
                    INSERT INTO __SCHEMA__.email_recipient_suppressions(tenant_id,address,source_message_id,release_allowed,
                            complaint)
                        VALUES ($1,evidence.address,evidence.source_message_id,false,evidence.complaint);
                    used:=used+1;
                ELSE CONTINUE;
                END IF;
                DELETE FROM __SCHEMA__.email_bounce_overflow v WHERE v.tenant_id=$1 AND v.address=evidence.address COLLATE "C";
                transferred:=transferred+1;
            END LOOP;
            SELECT count(*)::integer INTO outstanding FROM __SCHEMA__.email_bounce_overflow v WHERE v.tenant_id=$1;
            IF outstanding=0 AND hold.evidence_complete AND
                (SELECT count(*) FROM __SCHEMA__.email_bounce_hold_audit a WHERE a.tenant_id=$1)<10000 THEN
                INSERT INTO __SCHEMA__.email_bounce_hold_audit(tenant_id,revision,held_at,released_by)
                    VALUES ($1,hold.revision,hold.created_at,$2);
                DELETE FROM __SCHEMA__.email_bounce_holds h WHERE h.tenant_id=$1;
                RETURN QUERY SELECT 2,transferred,0;
            ELSE
                RETURN QUERY SELECT 1,transferred,outstanding;
            END IF;
        END
        $function$;

        -- The result shape grows: the role scripts grant the function again.
        DROP FUNCTION IF EXISTS __SCHEMA__.rystem_api_key_suppression_list(uuid,uuid,bigint,text,integer);
        CREATE FUNCTION __SCHEMA__.rystem_api_key_suppression_list(uuid,uuid,bigint,text,integer)
        RETURNS TABLE (address text,created_at timestamptz,actor_id uuid,revision uuid,is_hard_bounce boolean,
            can_release boolean,is_complaint boolean)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        BEGIN
            IF $1 IS NULL OR $1 IS DISTINCT FROM NULLIF(current_setting('rystem.tenant_id',true),'')::uuid
                OR $2 IS NULL OR $3 IS NULL OR $3<0 OR $5 IS NULL OR $5 NOT BETWEEN 1 AND 100
                THEN RETURN; END IF;
            PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id=$1 AND t.active FOR UPDATE;
            IF NOT FOUND THEN RETURN; END IF;
            PERFORM 1 FROM __SCHEMA__.administrators a WHERE a.tenant_id=$1 AND a.id=$2
                AND a.version=$3 AND a.enabled AND NOT a.must_change_password FOR UPDATE;
            IF NOT FOUND THEN RETURN; END IF;
            RETURN QUERY SELECT s.address,s.created_at,s.actor_id,s.revision,
                s.source_message_id IS NOT NULL AND NOT s.complaint,
                s.release_allowed AND s.source_message_id IS NULL,s.complaint
                FROM __SCHEMA__.email_recipient_suppressions s
                WHERE s.tenant_id=$1 AND ($4 IS NULL OR s.address>$4 COLLATE "C")
                ORDER BY s.address LIMIT $5;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_suppression_list(uuid,uuid,bigint,text,integer) FROM PUBLIC;

        -- organization. Answered recipients and complaints within the complaint window.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_sending_complaints(uuid)
            RETURNS TABLE (answered bigint, complaints bigint)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT COALESCE(sum(o.sample), 0), COALESCE(sum(o.complaints), 0)
            FROM __SCHEMA__.email_sending_outcomes o CROSS JOIN __SCHEMA__.email_sending_settings s
            WHERE o.tenant_id = $1 AND o.hour > date_bin('1 hour',
                clock_timestamp() - make_interval(hours => s.complaint_window_hours), timestamptz '2000-01-01 00:00:00Z')
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_sending_complaints(uuid) FROM PUBLIC;

        -- organization, when the recipient was answered, 1 when that answer was not counted. One complaint, counted in
        -- the hour of the answer; pauses as rystem_sending_count does.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_sending_complaint(uuid, timestamptz, integer) RETURNS void
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE settings __SCHEMA__.email_sending_settings%ROWTYPE; control __SCHEMA__.email_sending_controls%ROWTYPE;
                instant timestamptz := clock_timestamp(); epoch timestamptz := timestamptz '2000-01-01 00:00:00Z';
                totals record;
            BEGIN
                SELECT * INTO control FROM __SCHEMA__.email_sending_controls c WHERE c.tenant_id = $1 FOR UPDATE;
                IF NOT FOUND OR $2 < control.evaluate_from THEN RETURN; END IF;
                SELECT * INTO settings FROM __SCHEMA__.email_sending_settings;
                IF $2 < settings.complaints_since OR date_bin('1 hour', $2, epoch) <= date_bin('1 hour',
                    instant - make_interval(hours => settings.complaint_window_hours), epoch) THEN RETURN; END IF;
                INSERT INTO __SCHEMA__.email_sending_outcomes AS o (tenant_id, hour, sample, hard, complaints)
                    VALUES ($1, date_bin('1 hour', $2, epoch), $3, 0, 1)
                    ON CONFLICT (tenant_id, hour)
                    DO UPDATE SET sample = o.sample + EXCLUDED.sample, complaints = o.complaints + 1;
                IF control.paused_at IS NOT NULL OR NOT settings.auto_pause THEN RETURN; END IF;
                SELECT * INTO totals FROM __SCHEMA__.rystem_sending_complaints($1);
                IF totals.complaints < settings.minimum_complaints
                    OR totals.complaints * 1000 < settings.complaint_per_mille * totals.answered THEN RETURN; END IF;
                UPDATE __SCHEMA__.email_sending_controls c SET paused_at = instant, pause_automatic = true,
                        pause_reason = NULL, pause_sample = totals.answered, pause_hard = NULL,
                        pause_complaints = totals.complaints, announced = false, version = c.version + 1
                    WHERE c.tenant_id = $1;
                INSERT INTO __SCHEMA__.email_sending_events(tenant_id, action, details) VALUES ($1, 'paused_automatically',
                    jsonb_build_object('cause', 'complaints', 'answered', totals.answered,
                        'complaints', totals.complaints, 'windowHours', settings.complaint_window_hours));
                PERFORM __SCHEMA__.rystem_sending_hold($1);
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_sending_complaint(uuid, timestamptz, integer) FROM PUBLIC;

        -- What the listener needs to take a complaint report: nothing of it is secret.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_feedback_complaint_policy()
            RETURNS TABLE (bounce_host text, providers text[], addresses text[])
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT s.bounce_host, s.feedback_providers, s.feedback_addresses FROM __SCHEMA__.email_direct_settings s
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_feedback_complaint_policy() FROM PUBLIC;

        -- return-path token, the name it was written under, message of a Message-ID of ours, the domain of that
        -- Message-ID, lower-case recipients the report names, domain of the reported From, the signer whose DKIM
        -- signature the listener checked. All of them from what that signature covers. 0 nothing matches, 1 recorded, 2 already known, 3 the delivery has not
        -- finished: ask again later.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_feedback_complaint(uuid, text, uuid, text, text[], text, text)
            RETURNS integer LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE item __SCHEMA__.email_outbox%ROWTYPE; organization uuid; message uuid; unit uuid; named integer[];
                handed integer[]; own integer[]; running boolean; own_running boolean; target integer; answer record;
                recorded boolean := false;
            BEGIN
                IF $5 IS NULL OR cardinality($5) > 20 OR array_position($5, NULL) IS NOT NULL OR $7 IS NULL
                    OR length($7) NOT BETWEEN 1 AND 253 THEN RETURN 0; END IF;
                -- The token first: a secret of the platform, written in the envelope of one delivery and quoted by the
                -- signed report.
                IF $1 IS NOT NULL AND length($2) <= 253 THEN
                    SELECT d.tenant_id, d.message_id, d.id INTO organization, message, unit
                        FROM __SCHEMA__.email_outbox_deliveries d
                        JOIN __SCHEMA__.email_outbox e ON e.tenant_id = d.tenant_id AND e.id = d.message_id
                        WHERE d.return_path_token = $1
                            AND right($2, length(e.domain_name) + 1) = '.' || e.domain_name;
                END IF;
                IF message IS NULL AND $3 IS NOT NULL THEN
                    SELECT e.tenant_id, e.id INTO organization, message FROM __SCHEMA__.email_outbox e
                        WHERE e.id = $3 AND e.domain_name = $4;
                END IF;
                IF message IS NULL THEN RETURN 0; END IF;
                -- The organization first, as every writer of its rows does.
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = organization FOR UPDATE;
                SELECT e.* INTO item FROM __SCHEMA__.email_outbox e
                    WHERE e.tenant_id = organization AND e.id = message FOR UPDATE;
                -- The same 30 days as other feedback, and an author other than ours is not our message.
                IF NOT FOUND OR item.payload_purged_at IS NOT NULL OR item.recipients IS NULL
                    OR $6 IS NOT NULL AND $6 <> item.domain_name THEN RETURN 0; END IF;

                -- Who of the message has it, and who of the delivery the token names.
                SELECT COALESCE(array_agg(r.ordinal ORDER BY r.ordinal) FILTER (WHERE x.has_it), '{}'),
                        COALESCE(array_agg(r.ordinal ORDER BY r.ordinal) FILTER (WHERE x.has_it
                            AND (unit IS NULL OR d.id = unit)), '{}'),
                        COALESCE(bool_or(d.state = 'handing_off'), false),
                        COALESCE(bool_or(d.state = 'handing_off' AND (unit IS NULL OR d.id = unit)), false)
                    INTO handed, own, running, own_running
                    FROM __SCHEMA__.email_outbox_recipients r
                    JOIN __SCHEMA__.email_outbox_deliveries d ON d.tenant_id = r.tenant_id
                        AND d.message_id = r.message_id AND d.id = r.delivery_id
                    CROSS JOIN LATERAL (SELECT r.state IN ('accepted', 'uncertain')
                        AND COALESCE(item.completed_at, d.completed_at, clock_timestamp())
                            > clock_timestamp() - interval '720 hours' AS has_it) x
                    WHERE r.tenant_id = organization AND r.message_id = message;
                IF EXISTS (SELECT 1 FROM unnest(item.recipients) a(address)
                        WHERE lower(a.address COLLATE "C") = ANY($5)) THEN
                    -- The report says who: that one, or nobody.
                    named := ARRAY(SELECT o FROM unnest(handed) o
                        WHERE lower(item.recipients[o] COLLATE "C") = ANY($5) ORDER BY o);
                    IF cardinality(named) = 0 THEN
                        -- A report may overtake the end of the session that sent the message.
                        RETURN CASE WHEN running THEN 3 ELSE 0 END;
                    END IF;
                ELSE
                    IF own_running THEN RETURN 3; END IF;
                    IF cardinality(own) = 0 THEN RETURN 0; END IF;
                    -- The only one who got it; among several nobody in particular.
                    named := CASE WHEN cardinality(own) = 1 THEN own ELSE ARRAY[0] END;
                END IF;

                FOREACH target IN ARRAY named LOOP
                    INSERT INTO __SCHEMA__.email_complaints(tenant_id, message_id, recipient_index, provider)
                        VALUES (organization, message, target, $7) ON CONFLICT DO NOTHING;
                    IF NOT FOUND THEN CONTINUE; END IF;
                    recorded := true;
                    -- The recipient, or for an unknown one a recipient that says whether the message counts: not
                    -- through a relay the organization runs, and not to its own domains.
                    SELECT r.state, r.updated_at, d.kind, d.attempts,
                            d.kind <> 2 AND NOT __SCHEMA__.rystem_sending_own(organization, item.recipients[r.ordinal])
                                AS counts
                        INTO answer
                        FROM __SCHEMA__.email_outbox_recipients r
                        JOIN __SCHEMA__.email_outbox_deliveries d ON d.tenant_id = r.tenant_id
                            AND d.message_id = r.message_id AND d.id = r.delivery_id
                        WHERE r.tenant_id = organization AND r.message_id = message
                            AND r.ordinal = ANY(CASE WHEN target = 0 THEN own ELSE ARRAY[target] END)
                        ORDER BY 5 DESC, r.ordinal LIMIT 1;
                    IF target > 0 THEN
                        PERFORM __SCHEMA__.rystem_suppression_complaint(organization,
                            lower(item.recipients[target] COLLATE "C"), message);
                    END IF;
                    PERFORM __SCHEMA__.rystem_mail_event_append(organization, 'email.complained', message,
                        NULLIF(target, 0) - 1, answer.kind, CASE WHEN target > 0 THEN NULLIF(answer.attempts, 0) END,
                        NULL::smallint, NULL, 'complaint',
                        message::text || COALESCE(':' || NULLIF(target, 0), '') || ':complained');
                    IF answer.counts THEN
                        PERFORM __SCHEMA__.rystem_sending_complaint(organization, answer.updated_at,
                            CASE WHEN answer.state = 'uncertain' AND target > 0 THEN 1 ELSE 0 END);
                    END IF;
                END LOOP;
                RETURN CASE WHEN recorded THEN 1 ELSE 2 END;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_feedback_complaint(uuid, text, uuid, text, text[], text, text)
            FROM PUBLIC;

        -- actor organization, actor, credential version. The listed providers, the listed report addresses and the
        -- host of fbl@.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_feedback_read(uuid, uuid, bigint) RETURNS jsonb
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT jsonb_build_object('providers', s.feedback_providers, 'addresses', s.feedback_addresses,
                    'bounceHost', s.bounce_host, 'version', s.feedback_version)
            FROM __SCHEMA__.email_direct_settings s WHERE __SCHEMA__.rystem_platform_admin($1, $2, $3)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_platform_feedback_read(uuid, uuid, bigint) FROM PUBLIC;

        ALTER TABLE __SCHEMA__.email_transport_audit
            DROP CONSTRAINT IF EXISTS email_transport_audit_action_check,
            ADD CONSTRAINT email_transport_audit_action_check CHECK (action IN ('transport.saved', 'transport.tested',
                'policy.saved', 'platform_relay.saved', 'platform_relay.tested', 'message.test_sent',
                'direct.settings_saved', 'direct.enabled', 'direct.disabled', 'direct.address_saved',
                'direct.preflight_requested', 'direct.paused', 'direct.resumed',
                'unsubscribe.removed', 'unsubscribe.settings_saved', 'feedback.providers_saved'));

        -- actor organization, actor, credential version, expected version, providers, report addresses. 0 saved,
        -- 1 forbidden, 2 conflict, 5 invalid.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_feedback_save(uuid, uuid, bigint, bigint, text[], text[])
            RETURNS integer LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE known bigint;
            BEGIN
                IF NOT __SCHEMA__.rystem_platform_admin($1, $2, $3) THEN RETURN 1; END IF;
                IF $4 IS NULL OR $5 IS NULL OR cardinality($5) > 20 OR array_position($5, NULL) IS NOT NULL
                    OR EXISTS (SELECT 1 FROM unnest($5) v(entry) WHERE length(v.entry) NOT BETWEEN 3 AND 508)
                    OR $6 IS NULL OR cardinality($6) > 20 OR array_position($6, NULL) IS NOT NULL
                    OR EXISTS (SELECT 1 FROM unnest($6) v(entry) WHERE length(v.entry) NOT BETWEEN 3 AND 254)
                    THEN RETURN 5; END IF;
                SELECT s.feedback_version INTO known FROM __SCHEMA__.email_direct_settings s FOR UPDATE;
                IF known <> $4 THEN RETURN 2; END IF;
                UPDATE __SCHEMA__.email_direct_settings s SET feedback_providers = $5, feedback_addresses = $6,
                    feedback_version = s.feedback_version + 1;
                INSERT INTO __SCHEMA__.email_transport_audit (actor_tenant_id, actor_administrator_id, action)
                    VALUES ($1, $2, 'feedback.providers_saved');
                RETURN 0;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_platform_feedback_save(uuid, uuid, bigint, bigint, text[], text[])
            FROM PUBLIC;

        -- The result shape grows: the role scripts grant the function again.
        DROP FUNCTION IF EXISTS __SCHEMA__.rystem_delivery_sending_announce(integer);
        CREATE FUNCTION __SCHEMA__.rystem_delivery_sending_announce(integer)
            RETURNS TABLE (tenant_id uuid, sample integer, hard integer, complaints integer)
            LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            UPDATE __SCHEMA__.email_sending_controls c SET announced = true
                WHERE c.tenant_id IN (SELECT x.tenant_id FROM __SCHEMA__.email_sending_controls x
                    WHERE NOT x.announced AND x.paused_at <= clock_timestamp() - make_interval(secs => $1)
                    LIMIT 100 FOR UPDATE SKIP LOCKED)
                RETURNING c.tenant_id, c.pause_sample, COALESCE(c.pause_hard, 0), COALESCE(c.pause_complaints, 0)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_delivery_sending_announce(integer) FROM PUBLIC;

        -- As schema 73, with complaints.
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
                'complaints', jsonb_build_object('answered', m.answered, 'complaints', m.complaints,
                    'windowHours', s.complaint_window_hours, 'minimumComplaints', s.minimum_complaints,
                    'perMille', s.complaint_per_mille),
                'paused', CASE WHEN c.paused_at IS NOT NULL THEN jsonb_build_object('since', c.paused_at,
                    'automatic', c.pause_automatic, 'reason', c.pause_reason, 'answered', c.pause_sample,
                    'failures', c.pause_hard, 'complaints', c.pause_complaints) END,
                -- Why a pause was released is the operator's own note.
                'history', (SELECT COALESCE(jsonb_agg(jsonb_build_object('at', h.at, 'action', h.action,
                        'reason', CASE WHEN h.action = 'paused' THEN h.reason END,
                        'answered', h.details->'answered', 'failures', h.details->'failures',
                        'complaints', h.details->'complaints') ORDER BY h.id DESC), '[]'::jsonb)
                    FROM (SELECT e.id, e.at, e.action, e.reason, e.details FROM __SCHEMA__.email_sending_events e
                        WHERE e.tenant_id = $1 AND e.action IN ('paused', 'paused_automatically', 'released')
                        ORDER BY e.id DESC LIMIT 20) h))
            FROM __SCHEMA__.email_sending_controls c
            CROSS JOIN __SCHEMA__.email_sending_settings s
            CROSS JOIN LATERAL __SCHEMA__.rystem_sending_limits($1) l
            CROSS JOIN LATERAL __SCHEMA__.rystem_sending_used($1, clock_timestamp()) u
            CROSS JOIN LATERAL __SCHEMA__.rystem_sending_failures($1) f
            CROSS JOIN LATERAL __SCHEMA__.rystem_sending_complaints($1) m
            WHERE c.tenant_id = $1 AND __SCHEMA__.rystem_transport_admin($1, $2, $3)
            $function$;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_sending_overview(uuid, uuid, bigint) RETURNS jsonb
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT jsonb_build_object(
                'settings', (SELECT jsonb_build_object('startingPerHour', s.starting_per_hour,
                        'startingPerDay', s.starting_per_day, 'standardPerHour', s.standard_per_hour,
                        'standardPerDay', s.standard_per_day, 'perMessage', s.per_message, 'autoPause', s.auto_pause,
                        'windowHours', s.window_hours, 'minimumSample', s.minimum_sample,
                        'minimumHard', s.minimum_hard, 'hardPercent', s.hard_percent,
                        'complaintWindowHours', s.complaint_window_hours, 'minimumComplaints', s.minimum_complaints,
                        'complaintPerMille', s.complaint_per_mille, 'version', s.version)
                    FROM __SCHEMA__.email_sending_settings s),
                'organizations', (SELECT COALESCE(jsonb_agg(v.item ORDER BY v.position), '[]'::jsonb) FROM (
                    SELECT row_number() OVER (ORDER BY c.paused_at IS NULL, u.last_day DESC, t.name, t.id) AS position,
                        jsonb_build_object('organizationId', t.id, 'organizationName', t.name,
                            'level', CASE WHEN c.standard THEN 'standard' ELSE 'starting' END,
                            'perHour', l.per_hour, 'perDay', l.per_day,
                            'ownPerHour', c.per_hour, 'ownPerDay', c.per_day,
                            'used', jsonb_build_object('lastHour', u.last_hour, 'lastDay', u.last_day),
                            'failures', jsonb_build_object('answered', f.answered, 'permanent', f.failed),
                            'complaints', jsonb_build_object('answered', m.answered, 'complaints', m.complaints),
                            'paused', CASE WHEN c.paused_at IS NOT NULL THEN jsonb_build_object('since', c.paused_at,
                                'automatic', c.pause_automatic, 'reason', c.pause_reason,
                                'answered', c.pause_sample, 'failures', c.pause_hard,
                                'complaints', c.pause_complaints) END,
                            'version', c.version) AS item
                    FROM __SCHEMA__.email_sending_controls c
                    JOIN __SCHEMA__.tenants t ON t.id = c.tenant_id
                    CROSS JOIN LATERAL __SCHEMA__.rystem_sending_limits(c.tenant_id) l
                    CROSS JOIN LATERAL __SCHEMA__.rystem_sending_used(c.tenant_id, clock_timestamp()) u
                    CROSS JOIN LATERAL __SCHEMA__.rystem_sending_failures(c.tenant_id) f
                    CROSS JOIN LATERAL __SCHEMA__.rystem_sending_complaints(c.tenant_id) m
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
                        complaint_window_hours = ($5->>'complaintWindowHours')::integer,
                        minimum_complaints = ($5->>'minimumComplaints')::integer,
                        complaint_per_mille = ($5->>'complaintPerMille')::integer,
                        version = version + 1;
                EXCEPTION WHEN check_violation OR not_null_violation OR invalid_text_representation
                    OR numeric_value_out_of_range THEN RETURN 4;
                END;
                INSERT INTO __SCHEMA__.email_sending_events(action, actor_tenant_id, actor_id, details)
                    VALUES ('settings', $1, $2, $5);
                RETURN 1;
            END
            $function$;

        -- As schema 73, and the complaints of an earlier pause are cleared.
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
                    pause_reason = $6, pause_sample = NULL, pause_hard = NULL, pause_complaints = NULL, announced = true,
                    version = c.version + 1
                    WHERE c.tenant_id = $4;
                PERFORM __SCHEMA__.rystem_sending_hold($4);
                INSERT INTO __SCHEMA__.email_sending_events(tenant_id, action, actor_tenant_id, actor_id, reason)
                    VALUES ($4, 'paused', $1, $2, $6);
                RETURN 1;
            END
            $function$;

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
                    pause_reason = NULL, pause_sample = NULL, pause_hard = NULL, pause_complaints = NULL, announced = true,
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
        """;
}
