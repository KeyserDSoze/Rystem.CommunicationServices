namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration075
{
    internal const string Sql = """
        -- The content filter of outgoing mail (015, ADR 0280). A message it refuses is not stored, and one taken while
        -- no filter could be reached is stored like any other: of both only how many of each organization, by hour.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_content_counts (
            tenant_id uuid NOT NULL,
            hour timestamptz NOT NULL,
            refused integer NOT NULL DEFAULT 0 CHECK (refused >= 0),
            unchecked integer NOT NULL DEFAULT 0 CHECK (unchecked >= 0),
            PRIMARY KEY (tenant_id, hour)
        );
        REVOKE ALL ON __SCHEMA__.email_content_counts FROM PUBLIC;

        -- organization, refused, accepted unchecked. Hours older than the month shown are removed.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_content_count(uuid, integer, integer) RETURNS void
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE instant timestamptz := clock_timestamp();
            BEGIN
                INSERT INTO __SCHEMA__.email_content_counts AS c (tenant_id, hour, refused, unchecked)
                    VALUES ($1, date_bin('1 hour', instant, timestamptz '2000-01-01 00:00:00Z'), $2, $3)
                    ON CONFLICT (tenant_id, hour) DO UPDATE
                    SET refused = c.refused + EXCLUDED.refused, unchecked = c.unchecked + EXCLUDED.unchecked;
                DELETE FROM __SCHEMA__.email_content_counts c
                    WHERE c.tenant_id = $1 AND c.hour < instant - interval '31 days';
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_content_count(uuid, integer, integer) FROM PUBLIC;

        -- organization. Each figure for the last 24 hours and for the last 30 days.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_content_counts(uuid)
            RETURNS TABLE (refused_day bigint, refused_month bigint, unchecked_day bigint, unchecked_month bigint)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT COALESCE(sum(c.refused) FILTER (WHERE c.hour > clock_timestamp() - interval '24 hours'), 0),
                COALESCE(sum(c.refused), 0),
                COALESCE(sum(c.unchecked) FILTER (WHERE c.hour > clock_timestamp() - interval '24 hours'), 0),
                COALESCE(sum(c.unchecked), 0)
            FROM __SCHEMA__.email_content_counts c
            WHERE c.tenant_id = $1 AND c.hour > clock_timestamp() - interval '720 hours'
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_content_counts(uuid) FROM PUBLIC;

        -- Every accepted message passes here, in the transaction of the acceptance. What accepts it says what the
        -- filter saw, in settings of that transaction: the sender name it judged ('n' and the name), which must be
        -- the one queued, or that nothing could judge the message, which is counted.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_outbox_judged() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE judged text := current_setting('rystem.content_sender_name', true);
            BEGIN
                IF judged LIKE 'n%' AND NEW.from_display_name IS DISTINCT FROM NULLIF(substr(judged, 2), '') THEN
                    RAISE EXCEPTION 'the sender was renamed while the message was judged' USING ERRCODE = 'RY412';
                END IF;
                IF current_setting('rystem.content_unchecked', true) = 'true' THEN
                    PERFORM __SCHEMA__.rystem_content_count(NEW.tenant_id, 0, 1);
                END IF;
                RETURN NULL;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_outbox_judged() FROM PUBLIC;
        DROP TRIGGER IF EXISTS email_outbox_judged ON __SCHEMA__.email_outbox;
        CREATE TRIGGER email_outbox_judged AFTER INSERT ON __SCHEMA__.email_outbox
            FOR EACH ROW EXECUTE FUNCTION __SCHEMA__.rystem_outbox_judged();

        -- Asked before a message is judged, so that a paused or exhausted organization does not load the filter:
        -- the sender's name and the verdict of rystem_sending_verdict. Acceptance checks both again, under its lock.
        -- organization, key, sender, recipients.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_content_precheck(uuid, uuid, uuid, integer)
            RETURNS TABLE (sender_name text, verdict integer, allowed integer, span text, retry_seconds integer)
            LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT s.display_name::text, v.verdict, v.allowed, v.span, v.retry_seconds
            FROM __SCHEMA__.email_senders s CROSS JOIN LATERAL __SCHEMA__.rystem_sending_verdict($1, $4, $4) v
            WHERE s.tenant_id = $1 AND s.id = $3
                AND EXISTS (SELECT 1 FROM __SCHEMA__.email_api_keys k WHERE k.tenant_id = $1 AND k.id = $2)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_content_precheck(uuid, uuid, uuid, integer) FROM PUBLIC;
        -- actor organization, actor, credential version, sender, recipients.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_admin_content_precheck(uuid, uuid, bigint, uuid, integer)
            RETURNS TABLE (sender_name text, verdict integer, allowed integer, span text, retry_seconds integer)
            LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT s.display_name::text, v.verdict, v.allowed, v.span, v.retry_seconds
            FROM __SCHEMA__.email_senders s CROSS JOIN LATERAL __SCHEMA__.rystem_sending_verdict($1, $5, $5) v
            WHERE s.tenant_id = $1 AND s.id = $4 AND __SCHEMA__.rystem_transport_admin($1, $2, $3)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_admin_content_precheck(uuid, uuid, bigint, uuid, integer) FROM PUBLIC;

        -- One way to count a refusal for each role that accepts mail: organization and who asked to send.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_content_refused(uuid, uuid) RETURNS void
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT __SCHEMA__.rystem_content_count($1, 1, 0)
            WHERE EXISTS (SELECT 1 FROM __SCHEMA__.email_api_keys k WHERE k.tenant_id = $1 AND k.id = $2)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_content_refused(uuid, uuid) FROM PUBLIC;
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_admin_content_refused(uuid, uuid, bigint) RETURNS void
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT __SCHEMA__.rystem_content_count($1, 1, 0) WHERE __SCHEMA__.rystem_transport_admin($1, $2, $3)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_admin_content_refused(uuid, uuid, bigint) FROM PUBLIC;
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_submit_content_refused(uuid, uuid) RETURNS void
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT __SCHEMA__.rystem_content_count($1, 1, 0)
            WHERE EXISTS (SELECT 1 FROM __SCHEMA__.mail_principals p WHERE p.tenant_id = $1 AND p.id = $2)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_submit_content_refused(uuid, uuid) FROM PUBLIC;

        -- A repeated request is not judged again, so it is recognized before the filter is asked. As
        -- rystem_api_key_outbox_enqueue answers one, without storing anything: 9 not seen, 2 the same request,
        -- 3 another one under its key, 0 not allowed.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_outbox_replay(
            uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,integer)
        RETURNS TABLE (status integer,message_id uuid)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE prior __SCHEMA__.email_outbox%ROWTYPE;
        BEGIN
            IF $12 IS NULL OR $12 COLLATE "C" !~ '^[A-Za-z0-9._-]{1,128}$' OR $13 IS NULL OR octet_length($13)<>32
                THEN RETURN QUERY SELECT 0,NULL::uuid; RETURN; END IF;
            PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id=$1 AND t.active FOR UPDATE;
            IF NOT FOUND OR NOT __SCHEMA__.rystem_api_key_send_current($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)
                THEN RETURN QUERY SELECT 0,NULL::uuid; RETURN; END IF;
            SELECT * INTO prior FROM __SCHEMA__.email_outbox e
                WHERE e.tenant_id=$1 AND e.key_id=$2 AND e.idempotency_key=$12 COLLATE "C";
            IF NOT FOUND THEN RETURN QUERY SELECT 9,NULL::uuid;
            ELSIF prior.request_fingerprint IS NULL AND prior.fingerprint=$13 AND prior.fingerprint_version=$14
                AND prior.sender_id=$3 AND prior.domain_id=$4
                AND prior.sender_address=$5 COLLATE "C" AND prior.domain_name=$6 COLLATE "C"
                THEN RETURN QUERY SELECT 2,prior.id;
            ELSE RETURN QUERY SELECT 3,NULL::uuid;
            END IF;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_outbox_replay(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,integer) FROM PUBLIC;

        -- actor organization, actor, credential version, idempotency key, request fingerprint. As the template test
        -- answers a repeated request: no row unless the actor administers the organization, 9 not seen, 0 the same
        -- test, 13 another one under its request.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_admin_outbox_test_replay(uuid, uuid, bigint, text, bytea)
            RETURNS TABLE (status integer, message_id uuid)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE prior record;
            BEGIN
                IF NOT __SCHEMA__.rystem_transport_admin($1, $2, $3) THEN RETURN; END IF;
                SELECT e.id, e.request_fingerprint INTO prior FROM __SCHEMA__.email_outbox e
                    WHERE e.tenant_id = $1 AND e.key_id IS NULL AND e.idempotency_key = $4 COLLATE "C";
                IF NOT FOUND THEN RETURN QUERY SELECT 9, NULL::uuid;
                ELSIF prior.request_fingerprint = $5 THEN RETURN QUERY SELECT 0, prior.id;
                ELSE RETURN QUERY SELECT 13, NULL::uuid;
                END IF;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_admin_outbox_test_replay(uuid, uuid, bigint, text, bytea) FROM PUBLIC;

        -- As schema 74, with what the content filter refused and what was taken unchecked.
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
                            'contentRefused', jsonb_build_object('lastDay', x.refused_day, 'lastMonth', x.refused_month),
                            'contentUnchecked', jsonb_build_object('lastDay', x.unchecked_day,
                                'lastMonth', x.unchecked_month),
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
                    CROSS JOIN LATERAL __SCHEMA__.rystem_content_counts(c.tenant_id) x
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
        """;
}
