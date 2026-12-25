namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration068
{
    internal const string Sql = """
        -- The mail event outbox of specification 003 (003-FR-001 to FR-005, FR-021, FR-023). Events are appended by
        -- triggers on the state changes themselves, so that every producer records them in its own transaction.
        -- No foreign keys: events outlive their message, and a reference to the organization would take a row lock
        -- that the delivery functions, which already hold the message, could deadlock on.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_events (
            tenant_id uuid NOT NULL,
            id uuid NOT NULL DEFAULT gen_random_uuid(),
            type text NOT NULL CHECK (type IN ('email.accepted','email.relayed','email.delivered','email.deferred','email.bounced','email.failed',
                'email.uncertain','email.complained')),
            message_id uuid NOT NULL,
            recipient_index smallint CHECK (recipient_index BETWEEN 0 AND 19),
            sequence integer NOT NULL CHECK (sequence > 0),
            transport smallint CHECK (transport IN (1, 2, 3)),
            attempt integer CHECK (attempt > 0),
            smtp_code smallint CHECK (smtp_code BETWEEN 200 AND 599),
            enhanced_status text CHECK (enhanced_status ~ '^[245]\.[0-9]{1,3}\.[0-9]{1,3}$'),
            reason text CHECK (reason IN ('mailbox_unknown','rejected','domain_invalid','null_mx','message_too_large','temporary','throttled',
                'dns_unavailable','connection_failed','tls_policy','expired','authorization_denied','recipient_suppressed',
                'transport_unavailable','handoff_unknown','complaint')),
            occurred_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            dedupe_key text NOT NULL CHECK (length(dedupe_key) BETWEEN 1 AND 100),
            PRIMARY KEY (tenant_id, message_id, sequence),
            UNIQUE (tenant_id, dedupe_key)
        );
        CREATE INDEX IF NOT EXISTS email_events_age ON __SCHEMA__.email_events(occurred_at);
        -- The last number of each message; its row serializes concurrent appends.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_event_sequences (
            tenant_id uuid NOT NULL,
            message_id uuid NOT NULL,
            last_sequence integer NOT NULL,
            PRIMARY KEY (tenant_id, message_id)
        );
        REVOKE ALL ON __SCHEMA__.email_events, __SCHEMA__.email_event_sequences FROM PUBLIC;
        ALTER TABLE __SCHEMA__.email_events ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.email_events;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_events
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        ALTER TABLE __SCHEMA__.email_event_sequences ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.email_event_sequences;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_event_sequences
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);

        -- tenant, type, message, recipient index, transport, attempt, SMTP code, enhanced status, reason, dedupe key.
        -- No role is granted this function.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_event_append(uuid, text, uuid, integer, smallint, integer,
            smallint, text, text, text) RETURNS void
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE number integer;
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
                    VALUES ($1, $2, $3, $4, number, $5, $6, $7, $8, $9, $10);
            END
            $function$;

        -- recipient state, enhanced status, reason of the unit, suppressed: the reason of the catalog. Also used by
        -- the status of each recipient.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_event_reason(text, text, text, boolean) RETURNS text
            LANGUAGE sql IMMUTABLE SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT CASE $1
                WHEN 'uncertain' THEN 'handoff_unknown'
                WHEN 'expired' THEN 'expired'
                WHEN 'rejected' THEN CASE $2 WHEN '5.1.1' THEN 'mailbox_unknown' WHEN '5.1.2' THEN 'domain_invalid'
                    WHEN '5.1.10' THEN 'null_mx' WHEN '5.2.3' THEN 'message_too_large'
                    WHEN '5.3.4' THEN 'message_too_large' ELSE 'rejected' END
                WHEN 'failed' THEN CASE
                    WHEN $3 = 'authorization_denied' THEN 'authorization_denied'
                    WHEN $4 OR $3 = 'recipient_suppressed' THEN 'recipient_suppressed'
                    WHEN $3 IN ('auth_failed','not_configured','address_not_allowed','credential_unavailable','signing_unavailable',
                        'content_unavailable','content_unreadable') THEN 'transport_unavailable'
                    ELSE 'rejected' END
                WHEN 'deferred' THEN CASE
                    WHEN $3 = 'dns_failed' THEN 'dns_unavailable'
                    WHEN $3 IN ('connect_failed', 'connection_lost', 'timeout') THEN 'connection_failed'
                    WHEN $3 = 'tls_failed' THEN 'tls_policy'
                    WHEN $3 IN ('auth_failed','not_configured','address_not_allowed','credential_unavailable','signing_unavailable',
                        'content_unavailable','content_unreadable') THEN 'transport_unavailable'
                    WHEN $2 LIKE '4.7.%' THEN 'throttled'
                    ELSE 'temporary' END
                END
            $function$;

        -- The triggers below run at commit, when the unit and the message have their final values.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_event_accepted() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                PERFORM __SCHEMA__.rystem_mail_event_append(NEW.tenant_id, 'email.accepted', NEW.id, NULL,
                    (SELECT d.kind FROM __SCHEMA__.email_outbox_deliveries d
                        WHERE d.tenant_id = NEW.tenant_id AND d.message_id = NEW.id LIMIT 1),
                    NULL, NULL, NULL, NULL, NEW.id::text || ':accepted');
                RETURN NULL;
            END
            $function$;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_event_recipient() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE unit record; blocked boolean;
            BEGIN
                SELECT d.kind, d.attempts, d.reason, e.recipients[NEW.ordinal] AS address INTO unit
                    FROM __SCHEMA__.email_outbox_deliveries d
                    JOIN __SCHEMA__.email_outbox e ON e.tenant_id = d.tenant_id AND e.id = d.message_id
                    WHERE d.tenant_id = NEW.tenant_id AND d.message_id = NEW.message_id AND d.id = NEW.delivery_id;
                IF NOT FOUND THEN RETURN NULL; END IF;
                blocked := NEW.state = 'failed' AND (
                    EXISTS (SELECT 1 FROM __SCHEMA__.email_bounce_holds h WHERE h.tenant_id = NEW.tenant_id)
                    OR EXISTS (SELECT 1 FROM __SCHEMA__.email_recipient_suppressions s
                        WHERE s.tenant_id = NEW.tenant_id AND s.address = lower(unit.address COLLATE "C")));
                PERFORM __SCHEMA__.rystem_mail_event_append(NEW.tenant_id,
                    CASE NEW.state WHEN 'accepted' THEN CASE WHEN unit.kind = 3 THEN 'email.delivered' ELSE 'email.relayed' END
                        WHEN 'deferred' THEN 'email.deferred' WHEN 'rejected' THEN 'email.bounced'
                        WHEN 'uncertain' THEN 'email.uncertain' ELSE 'email.failed' END,
                    NEW.message_id, NEW.ordinal - 1, unit.kind, NULLIF(unit.attempts, 0), NEW.reply_code,
                    NEW.enhanced_status,
                    __SCHEMA__.rystem_mail_event_reason(NEW.state, NEW.enhanced_status, unit.reason, blocked),
                    NEW.message_id::text || ':' || NEW.ordinal || ':' || CASE NEW.state
                        WHEN 'deferred' THEN 'deferred:' || unit.attempts WHEN 'rejected' THEN 'bounced' ELSE NEW.state END);
                RETURN NULL;
            END
            $function$;

        -- A report that arrives later, by either feedback channel: kind 1 is a delay, 2 a bounce.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_event_bounce() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE unit record;
            BEGIN
                SELECT d.kind, d.attempts, e.recipients[NEW.recipient_index] AS address INTO unit
                    FROM __SCHEMA__.email_outbox_recipients r
                    JOIN __SCHEMA__.email_outbox_deliveries d ON d.tenant_id = r.tenant_id AND d.message_id = r.message_id
                        AND d.id = r.delivery_id
                    JOIN __SCHEMA__.email_outbox e ON e.tenant_id = r.tenant_id AND e.id = r.message_id
                    WHERE r.tenant_id = NEW.tenant_id AND r.message_id = NEW.message_id AND r.ordinal = NEW.recipient_index;
                IF NOT FOUND THEN RETURN NULL; END IF;
                PERFORM __SCHEMA__.rystem_mail_event_append(NEW.tenant_id,
                    CASE NEW.kind WHEN 2 THEN 'email.bounced' ELSE 'email.deferred' END,
                    NEW.message_id, NEW.recipient_index - 1, unit.kind, NULLIF(unit.attempts, 0), NULL, NULL,
                    CASE WHEN NEW.kind = 1 THEN 'temporary'
                        -- Only an unknown mailbox suppresses the address the report is about.
                        WHEN EXISTS (SELECT 1 FROM __SCHEMA__.email_recipient_suppressions s WHERE s.tenant_id = NEW.tenant_id
                            AND s.source_message_id = NEW.message_id AND s.address = lower(unit.address COLLATE "C"))
                        THEN 'mailbox_unknown' ELSE 'rejected' END,
                    NEW.message_id::text || ':' || NEW.recipient_index || ':'
                        || CASE NEW.kind WHEN 2 THEN 'bounced' ELSE 'delayed' END);
                RETURN NULL;
            END
            $function$;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_event_forget() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                DELETE FROM __SCHEMA__.email_event_sequences s WHERE s.tenant_id = OLD.tenant_id AND s.message_id = OLD.id;
                RETURN NULL;
            END
            $function$;

        DROP TRIGGER IF EXISTS email_outbox_accepted_event ON __SCHEMA__.email_outbox;
        CREATE CONSTRAINT TRIGGER email_outbox_accepted_event AFTER INSERT ON __SCHEMA__.email_outbox
            DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION __SCHEMA__.rystem_mail_event_accepted();
        DROP TRIGGER IF EXISTS email_outbox_recipient_event ON __SCHEMA__.email_outbox_recipients;
        CREATE CONSTRAINT TRIGGER email_outbox_recipient_event AFTER UPDATE OF state ON __SCHEMA__.email_outbox_recipients
            DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
            WHEN (NEW.state <> 'pending' AND (OLD.state IS DISTINCT FROM NEW.state OR NEW.state = 'deferred'))
            EXECUTE FUNCTION __SCHEMA__.rystem_mail_event_recipient();
        DROP TRIGGER IF EXISTS email_recipient_bounce_event ON __SCHEMA__.email_recipient_bounces;
        CREATE CONSTRAINT TRIGGER email_recipient_bounce_event AFTER INSERT OR UPDATE OF kind
            ON __SCHEMA__.email_recipient_bounces DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
            EXECUTE FUNCTION __SCHEMA__.rystem_mail_event_bounce();
        DROP TRIGGER IF EXISTS email_outbox_event_forget ON __SCHEMA__.email_outbox;
        CREATE TRIGGER email_outbox_event_forget AFTER DELETE ON __SCHEMA__.email_outbox
            FOR EACH ROW EXECUTE FUNCTION __SCHEMA__.rystem_mail_event_forget();

        -- As at schema 48, and events older than 30 days are removed.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_outbox_retention()
        RETURNS TABLE (purged integer,deleted integer)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE cutoff timestamptz:=clock_timestamp(); target_tenant uuid; item record;
            scrubbed integer:=0; removed integer:=0;
        BEGIN
            -- Events have their own age (003-FR-021): 30 days, whether or not their message still exists.
            DELETE FROM __SCHEMA__.email_events e WHERE (e.tenant_id,e.message_id,e.sequence) IN (
                SELECT o.tenant_id,o.message_id,o.sequence FROM __SCHEMA__.email_events o
                WHERE o.occurred_at<=cutoff-interval '720 hours' ORDER BY o.occurred_at LIMIT 10000 FOR UPDATE SKIP LOCKED);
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

        -- It only reads; as a helper of the reads below it sees their moment.
        ALTER FUNCTION __SCHEMA__.rystem_api_key_outbox_status(uuid, uuid, uuid) STABLE;

        -- Polling by the key that sent the message (003-FR-023). The scope is that of the status function.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_outbox_recipients(uuid, uuid, uuid)
            RETURNS TABLE (recipient_index integer, transport smallint, state text, attempt_count integer,
                smtp_code integer, enhanced_status text, reason text, updated_at timestamptz)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT r.ordinal - 1, d.kind, now_state.name, d.attempts,
                -- The codes of the sending session say nothing about a report that arrived later.
                CASE WHEN b.kind IS NULL THEN r.reply_code::integer END,
                CASE WHEN b.kind IS NULL THEN r.enhanced_status END,
                -- The reason recorded with the change; derived again once the event has expired.
                COALESCE((SELECT v.reason FROM __SCHEMA__.email_events v WHERE v.tenant_id = r.tenant_id
                        AND v.message_id = r.message_id AND v.recipient_index = r.ordinal - 1
                        AND v.type = 'email.' || now_state.name ORDER BY v.sequence DESC LIMIT 1),
                    CASE WHEN b.kind = 2 THEN 'rejected' WHEN b.kind = 1 AND now_state.name = 'deferred' THEN 'temporary'
                        ELSE __SCHEMA__.rystem_mail_event_reason(r.state, r.enhanced_status, d.reason, false) END),
                greatest(r.updated_at, b.recorded_at)
            FROM __SCHEMA__.email_outbox_recipients r
            JOIN __SCHEMA__.email_outbox_deliveries d ON d.tenant_id = r.tenant_id AND d.message_id = r.message_id
                AND d.id = r.delivery_id
            LEFT JOIN __SCHEMA__.email_recipient_bounces b ON b.tenant_id = r.tenant_id
                AND b.message_id = r.message_id AND b.recipient_index = r.ordinal
            CROSS JOIN LATERAL (SELECT CASE
                    WHEN b.kind = 2 OR r.state = 'rejected' THEN 'bounced'
                    WHEN b.kind = 1 AND r.state IN ('accepted', 'uncertain') THEN 'deferred'
                    WHEN r.state = 'accepted' THEN CASE WHEN d.kind = 3 THEN 'delivered' ELSE 'relayed' END
                    WHEN r.state = 'expired' THEN 'failed'
                    ELSE r.state END AS name) now_state
            WHERE r.tenant_id = $1 AND r.message_id = $3
                AND EXISTS (SELECT 1 FROM __SCHEMA__.rystem_api_key_outbox_status($1, $2, $3))
            ORDER BY r.ordinal
            $function$;

        -- tenant, key, message, after sequence, limit.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_outbox_events(uuid, uuid, uuid, integer, integer)
            RETURNS TABLE (event_id uuid, type text, recipient_index integer, sequence integer, transport smallint,
                attempt integer, smtp_code integer, enhanced_status text, reason text, occurred_at timestamptz)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT e.id, e.type, e.recipient_index::integer, e.sequence, e.transport, e.attempt, e.smtp_code::integer,
                e.enhanced_status, e.reason, e.occurred_at
            FROM __SCHEMA__.email_events e
            WHERE e.tenant_id = $1 AND e.message_id = $3 AND e.sequence > $4
                AND EXISTS (SELECT 1 FROM __SCHEMA__.rystem_api_key_outbox_status($1, $2, $3))
            ORDER BY e.sequence
            LIMIT least(greatest($5, 1), 101)
            $function$;

        -- The same events for the organization's administrator: tenant, actor, version, message.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_admin_message_events(uuid, uuid, bigint, uuid)
            RETURNS TABLE (event_id uuid, type text, recipient_index integer, sequence integer, transport smallint,
                attempt integer, smtp_code integer, enhanced_status text, reason text, occurred_at timestamptz)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT e.id, e.type, e.recipient_index::integer, e.sequence, e.transport, e.attempt, e.smtp_code::integer,
                e.enhanced_status, e.reason, e.occurred_at
            FROM __SCHEMA__.email_events e
            WHERE e.tenant_id = $1 AND e.message_id = $4 AND __SCHEMA__.rystem_transport_admin($1, $2, $3)
            ORDER BY e.sequence
            LIMIT 1000
            $function$;

        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_mail_event_append(uuid, text, uuid, integer, smallint, integer, smallint, text, text, text),
            __SCHEMA__.rystem_mail_event_reason(text, text, text, boolean), __SCHEMA__.rystem_mail_event_accepted(),
            __SCHEMA__.rystem_mail_event_recipient(), __SCHEMA__.rystem_mail_event_bounce(),
            __SCHEMA__.rystem_mail_event_forget(), __SCHEMA__.rystem_api_key_outbox_recipients(uuid, uuid, uuid),
            __SCHEMA__.rystem_api_key_outbox_events(uuid, uuid, uuid, integer, integer),
            __SCHEMA__.rystem_admin_message_events(uuid, uuid, bigint, uuid) FROM PUBLIC;
        """;
}
