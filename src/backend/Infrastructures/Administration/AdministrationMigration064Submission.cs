namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration064Submission
{
    internal const string Sql = """
        -- Authenticated submission (009, 008-US-05): mail of a mailbox user waits in the outbox with its message held by
        -- reference in the content store. PostgresMailSubmit runs three functions and reads no table.
        ALTER TABLE __SCHEMA__.email_outbox
            ADD COLUMN IF NOT EXISTS principal_id uuid,
            ADD COLUMN IF NOT EXISTS mailbox_id uuid,
            ADD COLUMN IF NOT EXISTS content_id uuid,
            DROP CONSTRAINT IF EXISTS email_outbox_origin,
            ADD CONSTRAINT email_outbox_origin CHECK (origin IN ('api_key', 'portal_test', 'mailbox')
                AND (origin = 'api_key') = (key_id IS NOT NULL)
                AND (origin = 'api_key' OR (group_id IS NULL AND group_version IS NULL))
                AND (origin = 'mailbox') = (principal_id IS NOT NULL)
                AND (origin = 'mailbox') = (mailbox_id IS NOT NULL)
                AND (origin = 'mailbox') = (fingerprint_version = 4)),
            -- Held exactly while a submitted message may still be sent.
            DROP CONSTRAINT IF EXISTS email_outbox_content,
            ADD CONSTRAINT email_outbox_content CHECK (CASE WHEN origin = 'mailbox'
                AND state NOT IN ('sent', 'failed', 'uncertain') THEN content_id IS NOT NULL ELSE content_id IS NULL END),
            DROP CONSTRAINT IF EXISTS email_outbox_content_fk,
            ADD CONSTRAINT email_outbox_content_fk FOREIGN KEY (tenant_id, content_id)
                REFERENCES __SCHEMA__.mail_content(tenant_id, id),
            DROP CONSTRAINT IF EXISTS email_outbox_fingerprint_version_check,
            ADD CONSTRAINT email_outbox_fingerprint_version_check CHECK (fingerprint_version IN (1,2,3,4)),
            DROP CONSTRAINT IF EXISTS outbox_payload_retention,
            ADD CONSTRAINT outbox_payload_retention CHECK (
                (payload_purged_at IS NULL AND recipients IS NOT NULL AND CASE WHEN origin = 'mailbox'
                    THEN subject IS NULL AND text_body IS NULL AND html_body IS NULL
                    ELSE subject IS NOT NULL AND (text_body IS NOT NULL OR html_body IS NOT NULL) END)
                OR (payload_purged_at IS NOT NULL AND state IN ('sent','failed','uncertain')
                    AND recipients IS NULL AND reply_to IS NULL AND subject IS NULL
                    AND text_body IS NULL AND html_body IS NULL)),
            DROP CONSTRAINT IF EXISTS email_outbox_fingerprint_content_version,
            ADD CONSTRAINT email_outbox_fingerprint_content_version CHECK (
                payload_purged_at IS NOT NULL OR
                (fingerprint_version=1 AND html_body IS NULL) OR
                (fingerprint_version=2 AND html_body IS NOT NULL) OR
                fingerprint_version IN (3,4)),
            DROP CONSTRAINT IF EXISTS email_outbox_address_roles,
            ADD CONSTRAINT email_outbox_address_roles CHECK (
                (fingerprint_version<3 AND to_count IS NULL AND cc_count IS NULL AND reply_to IS NULL)
                OR (fingerprint_version=3 AND to_count IS NOT NULL AND cc_count IS NOT NULL
                    AND to_count BETWEEN 1 AND 20 AND cc_count BETWEEN 0 AND 20
                    AND (recipients IS NULL OR to_count+cc_count<=cardinality(recipients)))
                -- A submitted message may name nobody: every recipient is then a blind copy.
                OR (fingerprint_version=4 AND to_count IS NOT NULL AND cc_count IS NOT NULL AND reply_to IS NULL
                    AND to_count BETWEEN 0 AND 20 AND cc_count BETWEEN 0 AND 20
                    AND (recipients IS NULL OR to_count+cc_count<=cardinality(recipients))));
        CREATE INDEX IF NOT EXISTS email_outbox_principal_recent ON __SCHEMA__.email_outbox(tenant_id, principal_id, created_at)
            WHERE principal_id IS NOT NULL;

        -- A finished or scrubbed message lets its content go; the count lets the maintenance role remove the object.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_outbox_content() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF TG_WHEN = 'BEFORE' THEN
                    IF NEW.state IN ('sent', 'failed', 'uncertain') OR NEW.payload_purged_at IS NOT NULL THEN
                        NEW.content_id := NULL;
                    END IF;
                    RETURN NEW;
                END IF;
                IF TG_OP = 'INSERT' THEN
                    UPDATE __SCHEMA__.mail_content c SET refs = c.refs + 1, unreferenced_at = NULL, purge_lease = NULL,
                            purge_lease_until = NULL
                        WHERE c.tenant_id = NEW.tenant_id AND c.id = NEW.content_id;
                ELSIF TG_OP = 'DELETE' OR NEW.content_id IS DISTINCT FROM OLD.content_id THEN
                    UPDATE __SCHEMA__.mail_content c SET refs = c.refs - 1,
                            unreferenced_at = CASE WHEN c.refs = 1 THEN clock_timestamp() END
                        WHERE c.tenant_id = OLD.tenant_id AND c.id = OLD.content_id;
                END IF;
                RETURN NULL;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_outbox_content() FROM PUBLIC;
        DROP TRIGGER IF EXISTS email_outbox_content_release ON __SCHEMA__.email_outbox;
        CREATE TRIGGER email_outbox_content_release BEFORE UPDATE ON __SCHEMA__.email_outbox
            FOR EACH ROW WHEN (OLD.content_id IS NOT NULL) EXECUTE FUNCTION __SCHEMA__.rystem_outbox_content();
        DROP TRIGGER IF EXISTS email_outbox_content_taken ON __SCHEMA__.email_outbox;
        CREATE TRIGGER email_outbox_content_taken AFTER INSERT ON __SCHEMA__.email_outbox
            FOR EACH ROW WHEN (NEW.content_id IS NOT NULL) EXECUTE FUNCTION __SCHEMA__.rystem_outbox_content();
        DROP TRIGGER IF EXISTS email_outbox_content_dropped ON __SCHEMA__.email_outbox;
        CREATE TRIGGER email_outbox_content_dropped AFTER UPDATE OR DELETE ON __SCHEMA__.email_outbox
            FOR EACH ROW WHEN (OLD.content_id IS NOT NULL) EXECUTE FUNCTION __SCHEMA__.rystem_outbox_content();

        -- tenant, principal, address. The sending identity behind an address the principal may send as now: its own
        -- mailbox's address or one with send-as, never an alias, with a verified domain and a published key. No role
        -- is granted this function.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_submit_sender(uuid, uuid, text)
            RETURNS TABLE (mailbox_id uuid, sender_id uuid, domain_id uuid, address text, domain_name text,
                tenant_version bigint, sender_version bigint, domain_version bigint)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT m.id, s.id, snapshot.domain_id, snapshot.address, snapshot.domain_name, snapshot.tenant_version,
                snapshot.sender_version, snapshot.domain_version
            FROM __SCHEMA__.mail_addresses a
            JOIN __SCHEMA__.mail_mailboxes m ON m.tenant_id = a.tenant_id AND m.id = a.mailbox_id
                AND m.enabled AND m.deleted_at IS NULL
            JOIN __SCHEMA__.mail_principals p ON p.tenant_id = a.tenant_id AND p.id = $2 AND p.enabled
            JOIN __SCHEMA__.email_senders s ON s.tenant_id = a.tenant_id AND s.domain_id = a.domain_id
                AND lower(s.address) COLLATE "C" = a.address COLLATE "C"
            CROSS JOIN LATERAL __SCHEMA__.rystem_outbox_sender_snapshot(a.tenant_id, s.id) snapshot
            WHERE a.tenant_id = $1 AND a.address = lower($3) AND a.released_at IS NULL
                AND (m.owner_principal_id = $2 OR EXISTS (SELECT 1 FROM __SCHEMA__.mail_grants g
                    WHERE g.tenant_id = a.tenant_id AND g.mailbox_id = m.id AND g.principal_id = $2 AND g.rights & 4 = 4))
                AND __SCHEMA__.rystem_direct_dkim_current(a.tenant_id, snapshot.domain_id)
            ORDER BY s.id LIMIT 1
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_submit_sender(uuid, uuid, text) FROM PUBLIC;

        -- tenant, principal, from, recipients (empty to ask about the sender alone). Every gate before acceptance.
        -- 0 allowed, 1 not this sender, 2 recipient suppressed, 3 sending on hold, 4 the user's limit (30 messages a
        -- minute, 1000 recipients a day), 5 the organization's budget or capacity, 6 no transport, 7 domain not ready
        -- for direct delivery. No role is granted this function.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_submit_admission(uuid, uuid, text, text[]) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE sender record; selected smallint; instant timestamptz := clock_timestamp();
            BEGIN
                SELECT * INTO sender FROM __SCHEMA__.rystem_submit_sender($1, $2, $3);
                IF NOT FOUND THEN RETURN 1; END IF;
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

        -- tenant, principal, from, recipients. What MAIL, RCPT and the end of the data ask; nothing is written.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_submit_check(uuid, uuid, text, text[])
            RETURNS TABLE (status integer, scan boolean, sender text)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF $3 IS NULL OR $4 IS NULL OR cardinality($4) > 20 THEN
                    RETURN QUERY SELECT 1, true, NULL::text;
                    RETURN;
                END IF;
                RETURN QUERY SELECT __SCHEMA__.rystem_submit_admission($1, $2, $3, $4),
                    COALESCE((SELECT s.malware_scan FROM __SCHEMA__.mail_settings s WHERE s.tenant_id = $1), 1) = 1,
                    (SELECT s.address FROM __SCHEMA__.rystem_submit_sender($1, $2, $3) s);
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_submit_check(uuid, uuid, text, text[]) FROM PUBLIC;

        -- tenant. The record of a content object comes before the object (008-FR-018).
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_submit_reserve(uuid) RETURNS uuid
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE reserved uuid := gen_random_uuid();
            BEGIN
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 AND t.active FOR KEY SHARE;
                IF NOT FOUND THEN RETURN NULL; END IF;
                INSERT INTO __SCHEMA__.mail_content(tenant_id, id) VALUES ($1, reserved);
                RETURN reserved;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_submit_reserve(uuid) FROM PUBLIC;

        -- tenant, principal, from, content, length, SHA-256, envelope, recipients in To, Cc, Bcc order, To count,
        -- Cc count. status as rystem_submit_admission; 8 the content or the request cannot be queued.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_submit_enqueue(uuid, uuid, text, uuid, bigint, text, bytea,
            text[], integer, integer)
            RETURNS TABLE (status integer, message_id uuid)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            #variable_conflict use_column
            DECLARE sender record; selected smallint; window_hours integer; admission integer; instant timestamptz;
                new_id uuid := gen_random_uuid(); unit_id uuid := gen_random_uuid();
            BEGIN
                IF $3 IS NULL OR $4 IS NULL OR $5 IS NULL OR $5 NOT BETWEEN 1 AND 10551296
                    OR $6 IS NULL OR $6 !~ '^[0-9a-f]{64}$' OR $7 IS NULL OR octet_length($7) > 256
                    OR $8 IS NULL OR cardinality($8) NOT BETWEEN 1 AND 20 OR array_ndims($8) <> 1
                    OR $9 IS NULL OR $10 IS NULL OR $9 < 0 OR $10 < 0 OR $9 + $10 > cardinality($8)
                    OR EXISTS (SELECT 1 FROM unnest($8) v(address) WHERE address IS NULL
                        OR octet_length(address) NOT BETWEEN 3 AND 254 OR address ~ '[[:space:][:cntrl:]]')
                    OR (SELECT count(DISTINCT address COLLATE "C") FROM unnest($8) v(address)) <> cardinality($8)
                    THEN RETURN QUERY SELECT 8, NULL::uuid; RETURN; END IF;
                -- The organization first, as every acceptance does, so limits and authorization cannot race.
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 AND t.active FOR UPDATE;
                IF NOT FOUND THEN RETURN QUERY SELECT 1, NULL::uuid; RETURN; END IF;
                admission := __SCHEMA__.rystem_submit_admission($1, $2, $3, $8);
                IF admission <> 0 THEN RETURN QUERY SELECT admission, NULL::uuid; RETURN; END IF;
                SELECT * INTO sender FROM __SCHEMA__.rystem_submit_sender($1, $2, $3);
                IF NOT FOUND THEN RETURN QUERY SELECT 1, NULL::uuid; RETURN; END IF;
                SELECT c.selected_kind, c.retry_window_hours INTO selected, window_hours
                    FROM __SCHEMA__.email_transport_configurations c WHERE c.tenant_id = $1;
                -- Only a record reserved for a new object: never content that something else already holds.
                UPDATE __SCHEMA__.mail_content c SET stored = true, length = $5, sha256 = $6, envelope = $7
                    WHERE c.tenant_id = $1 AND c.id = $4 AND NOT c.stored AND c.refs = 0;
                IF NOT FOUND THEN RETURN QUERY SELECT 8, NULL::uuid; RETURN; END IF;
                instant := clock_timestamp();
                INSERT INTO __SCHEMA__.email_send_tenant_budget AS b (tenant_id, started_at, attempts) VALUES ($1, instant, 1)
                    ON CONFLICT (tenant_id) DO UPDATE SET
                        started_at = CASE WHEN b.started_at <= instant - interval '1 minute' THEN instant ELSE b.started_at END,
                        attempts = CASE WHEN b.started_at <= instant - interval '1 minute' THEN 1 ELSE b.attempts + 1 END;
                INSERT INTO __SCHEMA__.email_outbox(tenant_id, id, origin, sender_id, domain_id, sender_address,
                        domain_name, tenant_version, sender_version, domain_version, idempotency_key, fingerprint,
                        fingerprint_version, recipients, to_count, cc_count, principal_id, mailbox_id, content_id)
                    VALUES ($1, new_id, 'mailbox', sender.sender_id, sender.domain_id, sender.address, sender.domain_name,
                        sender.tenant_version, sender.sender_version, sender.domain_version, new_id::text,
                        decode($6, 'hex'), 4, $8, $9, $10, $2, sender.mailbox_id, $4);
                INSERT INTO __SCHEMA__.email_outbox_deliveries(tenant_id, message_id, id, kind, expires_at)
                    VALUES ($1, new_id, unit_id, selected, instant + make_interval(hours => window_hours));
                INSERT INTO __SCHEMA__.email_outbox_recipients(tenant_id, message_id, ordinal, delivery_id)
                    SELECT $1, new_id, ordinal, unit_id FROM generate_subscripts($8, 1) AS g(ordinal);
                RETURN QUERY SELECT 0, new_id;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_submit_enqueue(uuid, uuid, text, uuid, bigint, text, bytea, text[], integer, integer) FROM PUBLIC;

        -- tenant, message, unit, lease. Where the content of a claimed submitted message is, and nothing else.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_content(uuid, uuid, uuid, uuid)
            RETURNS TABLE (content_id uuid, length bigint, sha256 text, envelope bytea)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT c.id, c.length, c.sha256, c.envelope
            FROM __SCHEMA__.email_outbox_deliveries d
            JOIN __SCHEMA__.email_outbox e ON e.tenant_id = d.tenant_id AND e.id = d.message_id
            JOIN __SCHEMA__.mail_content c ON c.tenant_id = e.tenant_id AND c.id = e.content_id
            WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.id = $3 AND d.lease_id = $4 AND d.state = 'leased'
                AND d.lease_until > clock_timestamp() AND c.stored AND e.fingerprint = decode(c.sha256, 'hex')
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_delivery_content(uuid, uuid, uuid, uuid) FROM PUBLIC;

        -- As at schema 56; submitted mail needs the user's right to the address and the identity it was accepted with.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_outbox_send_current(uuid, uuid) RETURNS boolean
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT COALESCE((SELECT CASE e.origin
                    WHEN 'api_key' THEN __SCHEMA__.rystem_api_key_send_current(e.tenant_id, e.key_id, e.sender_id,
                        e.domain_id, e.sender_address, e.domain_name, e.tenant_version, e.sender_version,
                        e.domain_version, e.group_id, e.group_version)
                    WHEN 'mailbox' THEN EXISTS (
                        SELECT 1 FROM __SCHEMA__.rystem_submit_sender(e.tenant_id, e.principal_id, e.sender_address) s
                        WHERE s.mailbox_id = e.mailbox_id AND s.sender_id = e.sender_id AND s.domain_id = e.domain_id
                            AND s.address COLLATE "C" = e.sender_address COLLATE "C"
                            AND s.domain_name COLLATE "C" = e.domain_name COLLATE "C"
                            AND s.tenant_version = e.tenant_version AND s.sender_version = e.sender_version
                            AND s.domain_version = e.domain_version)
                    ELSE EXISTS (SELECT 1 FROM __SCHEMA__.rystem_outbox_sender_snapshot(e.tenant_id, e.sender_id) s
                        WHERE s.domain_id = e.domain_id AND s.address COLLATE "C" = e.sender_address COLLATE "C"
                            AND s.domain_name COLLATE "C" = e.domain_name COLLATE "C"
                            AND s.tenant_version = e.tenant_version AND s.sender_version = e.sender_version
                            AND s.domain_version = e.domain_version) END
                FROM __SCHEMA__.email_outbox e WHERE e.tenant_id = $1 AND e.id = $2), false)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_outbox_send_current(uuid, uuid) FROM PUBLIC;
        """;
}
