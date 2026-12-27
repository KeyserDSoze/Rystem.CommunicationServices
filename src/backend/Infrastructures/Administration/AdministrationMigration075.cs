namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration075
{
    internal const string Sql = """
        -- The content filter of outgoing mail (015, ADR 0280). A message it refuses is not stored: only how many of
        -- each organization, by hour.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_content_refusals (
            tenant_id uuid NOT NULL,
            hour timestamptz NOT NULL,
            refused integer NOT NULL CHECK (refused > 0),
            PRIMARY KEY (tenant_id, hour)
        );
        REVOKE ALL ON __SCHEMA__.email_content_refusals FROM PUBLIC;

        -- organization. One more refused message; hours older than the month shown are removed.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_content_refusal(uuid) RETURNS void
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE instant timestamptz := clock_timestamp();
            BEGIN
                INSERT INTO __SCHEMA__.email_content_refusals AS r (tenant_id, hour, refused)
                    VALUES ($1, date_bin('1 hour', instant, timestamptz '2000-01-01 00:00:00Z'), 1)
                    ON CONFLICT (tenant_id, hour) DO UPDATE SET refused = r.refused + 1;
                DELETE FROM __SCHEMA__.email_content_refusals r
                    WHERE r.tenant_id = $1 AND r.hour < instant - interval '31 days';
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_content_refusal(uuid) FROM PUBLIC;

        -- organization. Refused in the last 24 hours and in the last 30 days.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_content_refusals(uuid)
            RETURNS TABLE (last_day bigint, last_month bigint)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT COALESCE(sum(r.refused) FILTER (WHERE r.hour > clock_timestamp() - interval '24 hours'), 0),
                COALESCE(sum(r.refused), 0)
            FROM __SCHEMA__.email_content_refusals r
            WHERE r.tenant_id = $1 AND r.hour > clock_timestamp() - interval '720 hours'
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_content_refusals(uuid) FROM PUBLIC;

        -- One way to count a refusal for each role that accepts mail: organization and who asked to send.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_content_refused(uuid, uuid) RETURNS void
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT __SCHEMA__.rystem_content_refusal($1)
            WHERE EXISTS (SELECT 1 FROM __SCHEMA__.email_api_keys k WHERE k.tenant_id = $1 AND k.id = $2)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_content_refused(uuid, uuid) FROM PUBLIC;
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_admin_content_refused(uuid, uuid, bigint) RETURNS void
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT __SCHEMA__.rystem_content_refusal($1) WHERE __SCHEMA__.rystem_transport_admin($1, $2, $3)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_admin_content_refused(uuid, uuid, bigint) FROM PUBLIC;
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_submit_content_refused(uuid, uuid) RETURNS void
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT __SCHEMA__.rystem_content_refusal($1)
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

        -- As schema 74, with what the content filter refused.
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
                            'contentRefused', jsonb_build_object('lastDay', x.last_day, 'lastMonth', x.last_month),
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
                    CROSS JOIN LATERAL __SCHEMA__.rystem_content_refusals(c.tenant_id) x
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
