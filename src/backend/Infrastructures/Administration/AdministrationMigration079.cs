namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration079
{
    internal const string Sql = """
        -- Messages with attachments (001-US-02, ADR 0282): what a new one may refer to is decided as it is stored, the
        -- worker reads and scans the content it sends, and leases and failures allow for large messages.
        ALTER TABLE __SCHEMA__.email_outbox
            ADD COLUMN IF NOT EXISTS attachment_count smallint NOT NULL DEFAULT 0,
            ADD COLUMN IF NOT EXISTS content_bytes bigint NOT NULL DEFAULT 0;
        ALTER TABLE __SCHEMA__.email_outbox
            DROP CONSTRAINT IF EXISTS email_outbox_attachments_size,
            ADD CONSTRAINT email_outbox_attachments_size CHECK (attachment_count BETWEEN 0 AND 20
                AND content_bytes BETWEEN 0 AND 52428800 AND (attachment_count = 0) = (content_bytes = 0)),
            DROP CONSTRAINT IF EXISTS email_outbox_failure_code_check,
            ADD CONSTRAINT email_outbox_failure_code_check CHECK (failure_code IN ('handoff_unknown', 'retry_exhausted', 'authorization_denied', 'permanent_failure',
                    'recipient_suppressed', 'expired', 'attachment_rejected', 'message_too_large')),
            DROP CONSTRAINT IF EXISTS outbox_failure,
            ADD CONSTRAINT outbox_failure CHECK (
                (state = 'failed' AND failure_code IS NOT NULL AND failure_code IN ('retry_exhausted', 'authorization_denied', 'permanent_failure',
                    'recipient_suppressed', 'expired', 'attachment_rejected', 'message_too_large'))
                OR (state = 'uncertain' AND failure_code IS NOT NULL AND failure_code = 'handoff_unknown')
                OR (state NOT IN ('failed', 'uncertain') AND failure_code IS NULL));
        ALTER TABLE __SCHEMA__.email_events
            DROP CONSTRAINT IF EXISTS email_events_reason_check,
            ADD CONSTRAINT email_events_reason_check CHECK (reason IN ('mailbox_unknown','rejected','domain_invalid',
                'null_mx','message_too_large','temporary','throttled','dns_unavailable','connection_failed','tls_policy',
                'expired','authorization_denied','recipient_suppressed','transport_unavailable','handoff_unknown',
                'complaint','attachment_rejected'));

        -- organization, key, sender, uploads: their descriptors in the order asked, whatever their state, so that a
        -- repeat is recognized after they expired. Uploads of another organization, key or sender are not found.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_upload_resolve(uuid, uuid, uuid, uuid[])
            RETURNS TABLE (upload uuid, descriptor bytea, file_name text, media_type text, octets bigint, digest text)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT u.id, u.descriptor_sha256, u.file_name, u.media_type, u.length, u.content_sha256
                FROM unnest($4) WITH ORDINALITY AS v(id, ordinal)
                JOIN __SCHEMA__.email_uploads u ON u.tenant_id = $1 AND u.id = v.id AND u.key_id = $2 AND u.sender_id = $3
                WHERE EXISTS (SELECT 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 AND t.active)
                ORDER BY v.ordinal
            $function$;

        -- Every accepted message passes here, in the transaction of the acceptance. What accepts it lists the uploads
        -- in a setting of that transaction; anything that may not be sent now refuses the whole message.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_outbox_attach() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE requested text := NULLIF(current_setting('rystem.attachments', true), ''); ids uuid[];
                policy record; files record;
            BEGIN
                IF requested IS NULL THEN RETURN NULL; END IF;
                ids := string_to_array(requested, ',')::uuid[];
                SELECT p.* INTO policy FROM __SCHEMA__.rystem_attachment_policy(NEW.tenant_id) p;
                IF policy.max_attachments = 0 THEN
                    RAISE EXCEPTION 'attachments are off' USING ERRCODE = 'RY441';
                END IF;
                -- Locked so that the cleanup, which passes locked rows by, cannot take them while they are linked.
                PERFORM 1 FROM __SCHEMA__.email_uploads u WHERE u.tenant_id = NEW.tenant_id AND u.id = ANY(ids)
                    ORDER BY u.id FOR SHARE;
                SELECT count(*) FILTER (WHERE u.state = 'ready' AND u.expires_at > clock_timestamp()
                            AND u.content_deleted_at IS NULL) AS usable,
                        count(*) FILTER (WHERE u.scan_verdict = 'clean') AS clean,
                        COALESCE(max(u.length), 0) AS largest, COALESCE(sum(u.length), 0) AS octets INTO files
                    FROM unnest(ids) AS v(id) JOIN __SCHEMA__.email_uploads u ON u.tenant_id = NEW.tenant_id
                        AND u.id = v.id AND u.key_id = NEW.key_id AND u.sender_id = NEW.sender_id;
                IF files.usable <> cardinality(ids) THEN
                    RAISE EXCEPTION 'an upload cannot be used' USING ERRCODE = 'RY440';
                END IF;
                IF cardinality(ids) > policy.max_attachments OR files.largest > policy.max_attachment_bytes
                    OR files.octets > policy.max_total_bytes THEN
                    RAISE EXCEPTION 'the attachments exceed the policy' USING ERRCODE = 'RY442';
                END IF;
                IF policy.malware_scan = 'required' AND files.clean <> cardinality(ids) THEN
                    RAISE EXCEPTION 'an upload was not scanned' USING ERRCODE = 'RY443';
                END IF;
                INSERT INTO __SCHEMA__.email_outbox_attachments(tenant_id, message_id, ordinal, upload_id)
                    SELECT NEW.tenant_id, NEW.id, v.ordinal, v.id FROM unnest(ids) WITH ORDINALITY AS v(id, ordinal);
                UPDATE __SCHEMA__.email_outbox e SET attachment_count = cardinality(ids), content_bytes = files.octets
                    WHERE e.tenant_id = NEW.tenant_id AND e.id = NEW.id;
                RETURN NULL;
            END
            $function$;
        DROP TRIGGER IF EXISTS email_outbox_attach ON __SCHEMA__.email_outbox;
        CREATE TRIGGER email_outbox_attach AFTER INSERT ON __SCHEMA__.email_outbox
            FOR EACH ROW EXECUTE FUNCTION __SCHEMA__.rystem_outbox_attach();

        -- Whether a repeat names files with the same descriptors, in order, as the message it repeats.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_outbox_attachments_match(uuid, uuid) RETURNS boolean
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT ARRAY(SELECT u.descriptor_sha256 FROM __SCHEMA__.email_outbox_attachments a
                    JOIN __SCHEMA__.email_uploads u ON u.tenant_id = a.tenant_id AND u.id = a.upload_id
                    WHERE a.tenant_id = $1 AND a.message_id = $2 ORDER BY a.ordinal)
                = ARRAY(SELECT u.descriptor_sha256
                    FROM unnest(string_to_array(NULLIF(current_setting('rystem.attachments', true), ''), ',')::uuid[])
                        WITH ORDINALITY AS v(id, ordinal)
                    JOIN __SCHEMA__.email_uploads u ON u.tenant_id = $1 AND u.id = v.id ORDER BY v.ordinal)
            $function$;

        -- The content of the leased message, in order. A scan is owed when the organization requires one and the content
        -- has not passed it. Content a scanner found infected is told apart: its message fails without another look.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_attachments(uuid, uuid, uuid, uuid)
            RETURNS TABLE (upload uuid, file_name text, media_type text, octets bigint, digest text, envelope bytea,
                scan_pending boolean, infected boolean)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT u.id, u.file_name, u.media_type, u.length, u.content_sha256, u.envelope,
                    COALESCE(u.scan_verdict IS DISTINCT FROM 'clean' AND u.scan_verdict IS DISTINCT FROM 'infected'
                        AND (SELECT p.malware_scan FROM __SCHEMA__.rystem_attachment_policy($1) p) = 'required', false),
                    COALESCE(u.scan_verdict = 'infected', false)
                FROM __SCHEMA__.email_outbox_deliveries d
                JOIN __SCHEMA__.email_outbox_attachments a ON a.tenant_id = d.tenant_id AND a.message_id = d.message_id
                JOIN __SCHEMA__.email_uploads u ON u.tenant_id = a.tenant_id AND u.id = a.upload_id
                WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.id = $3 AND d.lease_id = $4 AND d.state = 'leased'
                    AND d.lease_until > clock_timestamp()
                ORDER BY a.ordinal
            $function$;

        -- tenant, message, unit, lease, upload, infected: what the scanner answered for content of the leased message.
        -- Infected content is refused for new messages; it is removed once no message needs it. An infected verdict
        -- stays: a later clean answer, of another message or scanner, changes nothing.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_scan_record(uuid, uuid, uuid, uuid, uuid, boolean)
            RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF $5 IS NULL OR $6 IS NULL THEN RETURN false; END IF;
                UPDATE __SCHEMA__.email_uploads u SET scan_verdict = CASE WHEN $6 THEN 'infected' ELSE 'clean' END,
                        scanned_at = clock_timestamp(), state = CASE WHEN $6 THEN 'rejected' ELSE u.state END
                    WHERE u.tenant_id = $1 AND u.id = $5 AND ($6 OR u.scan_verdict IS DISTINCT FROM 'infected')
                        AND EXISTS (SELECT 1 FROM __SCHEMA__.email_outbox_deliveries d
                        JOIN __SCHEMA__.email_outbox_attachments a ON a.tenant_id = d.tenant_id AND a.message_id = d.message_id
                        WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.id = $3 AND d.lease_id = $4 AND d.state = 'leased'
                            AND d.lease_until > clock_timestamp() AND a.upload_id = u.id);
                RETURN FOUND;
            END
            $function$;

        -- As schema 67, with attachments: version 3 without Cc, Bcc or Reply-To, and their descriptors compared.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_outbox_enqueue(
            uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],
            smallint DEFAULT NULL,text DEFAULT NULL,text DEFAULT NULL,bytea DEFAULT NULL)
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
                OR $18 IS NULL OR $18 NOT IN (1,2,3,5)
                -- Version 5 is the v3 layout with the unsubscribe option: 1 hosted, 2 custom.
                OR ($18=5)<>($22 IS NOT NULL) OR $22 NOT IN (1,2)
                OR ($22 IS NULL AND ($23 IS NOT NULL OR $24 IS NOT NULL OR $25 IS NOT NULL))
                OR ($22=1 AND (cardinality($14)<>1 OR $24 IS NOT NULL OR ($23 IS NULL)<>($25 IS NULL)
                    OR octet_length($25)<>32))
                OR ($22=2 AND (($23 IS NULL AND $24 IS NULL) OR $25 IS NOT NULL))
                OR ($23 IS NOT NULL AND (octet_length($23) NOT BETWEEN 9 AND 900 OR $23 !~ '^https://[!-~]+$'))
                OR ($24 IS NOT NULL AND (octet_length($24) NOT BETWEEN 3 AND 254 OR $24 ~ '[[:space:][:cntrl:]]'))
                OR ($18=1 AND $17 IS NOT NULL) OR ($18=2 AND $17 IS NULL)
                -- Attachments are part of version 3 and above.
                OR ($18<3 AND COALESCE(current_setting('rystem.attachments', true), '')<>'')
                OR ($18<3 AND ($19 IS NOT NULL OR $20 IS NOT NULL OR $21 IS NOT NULL))
                OR ($18 IN (3,5) AND ($19 IS NULL OR $20 IS NULL OR $19 NOT BETWEEN 1 AND 20 OR $20 NOT BETWEEN 0 AND 20
                    OR $19+$20>cardinality($14)
                    -- v3 needs a Cc, Bcc or Reply-To address, or attachments.
                    OR ($18=3 AND $19=cardinality($14) AND $21 IS NULL
                        AND COALESCE(current_setting('rystem.attachments', true), '')='')))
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
                IF prior.request_fingerprint IS NULL AND prior.fingerprint=$13 AND prior.fingerprint_version=$18 AND prior.sender_id=$3 AND prior.domain_id=$4
                    AND prior.sender_address=$5 COLLATE "C" AND prior.domain_name=$6 COLLATE "C"
                    AND (prior.payload_purged_at IS NOT NULL OR
                        (prior.recipients=$14 COLLATE "C" AND prior.subject=$15 COLLATE "C"
                            AND prior.text_body COLLATE "C" IS NOT DISTINCT FROM $16 COLLATE "C"
                            AND prior.html_body COLLATE "C" IS NOT DISTINCT FROM $17 COLLATE "C"
                            AND prior.to_count IS NOT DISTINCT FROM $19
                            AND prior.cc_count IS NOT DISTINCT FROM $20
                            AND prior.reply_to IS NOT DISTINCT FROM $21 COLLATE "C"
                            AND __SCHEMA__.rystem_outbox_attachments_match($1,prior.id)
                            AND prior.unsubscribe_mode IS NOT DISTINCT FROM $22
                            AND prior.unsubscribe_mailto IS NOT DISTINCT FROM $24 COLLATE "C"
                            -- A hosted link is new at every request; the caller's URL is not.
                            AND ($22 IS DISTINCT FROM 2 OR prior.unsubscribe_url IS NOT DISTINCT FROM $23 COLLATE "C")))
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
                    OR c.selected_kind=2 AND COALESCE(p.allow_tenant_relay,true) AND c.relay_secret IS NOT NULL
                    OR c.selected_kind=3 AND __SCHEMA__.rystem_direct_allowed($1));
            IF NOT FOUND THEN RETURN QUERY SELECT 7,NULL::uuid; RETURN; END IF;
            -- Direct delivery is accepted only from a ready domain (002-FR-041).
            IF selected=3 AND NOT __SCHEMA__.rystem_direct_domain_ready($1,$4)
                THEN RETURN QUERY SELECT 10,NULL::uuid; RETURN; END IF;
            IF EXISTS (SELECT 1 FROM __SCHEMA__.email_bounce_holds h WHERE h.tenant_id=$1)
                THEN RETURN QUERY SELECT 5,NULL::uuid; RETURN; END IF;
            IF EXISTS (SELECT 1 FROM __SCHEMA__.email_recipient_suppressions s
                WHERE s.tenant_id=$1 AND s.address=ANY(ARRAY(SELECT lower(v.address COLLATE "C") FROM unnest($14) AS v(address))))
                THEN RETURN QUERY SELECT 6,NULL::uuid; RETURN; END IF;
            -- After suppression: an unsubscribe blocks only mail that offers to unsubscribe (002-FR-044).
            IF $22 IS NOT NULL AND EXISTS (SELECT 1 FROM __SCHEMA__.email_unsubscribes u
                WHERE u.tenant_id=$1 AND u.sender_address=lower($5 COLLATE "C")
                    AND u.address=ANY(ARRAY(SELECT lower(v.address COLLATE "C") FROM unnest($14) AS v(address))))
                THEN RETURN QUERY SELECT 11,NULL::uuid; RETURN; END IF;
            IF $22=1 AND $23 IS NULL THEN RETURN QUERY SELECT 12,NULL::uuid; RETURN; END IF;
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
                fingerprint_version,recipients,subject,text_body,html_body,to_count,cc_count,reply_to,from_display_name,
                unsubscribe_mode,unsubscribe_url,unsubscribe_mailto)
                VALUES ($1,new_id,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$18,$14,$15,$16,$17,$19,$20,$21,
                    -- The name in force at acceptance; a later rename does not change this message.
                    (SELECT s.display_name FROM __SCHEMA__.email_senders s WHERE s.tenant_id=$1 AND s.id=$3),
                    $22,$23,$24);
            IF $22=1 THEN
                DELETE FROM __SCHEMA__.email_unsubscribe_tokens k WHERE k.tenant_id=$1 AND k.expires_at<clock_timestamp();
                INSERT INTO __SCHEMA__.email_unsubscribe_tokens(token_hash,tenant_id,sender_address,address,expires_at)
                    VALUES ($25,$1,lower($5 COLLATE "C"),lower($14[1] COLLATE "C"),clock_timestamp()+interval '1 year');
            END IF;
            INSERT INTO __SCHEMA__.email_outbox_deliveries(tenant_id,message_id,id,kind,expires_at)
                VALUES ($1,new_id,unit_id,selected,clock_timestamp()+make_interval(hours=>window_hours));
            INSERT INTO __SCHEMA__.email_outbox_recipients(tenant_id,message_id,ordinal,delivery_id)
                SELECT $1,new_id,g.ordinal,unit_id FROM generate_subscripts($14,1) AS g(ordinal);
            RETURN QUERY SELECT 1,new_id;
        END
        $function$;

        -- As schema 73, and the lease of the claim allows for the content to be read, scanned and signed. In settings of
        -- its transaction the caller may name organizations to leave aside, and must ask for messages with files: a
        -- worker of the release before, still running during an upgrade, would fail one it cannot write.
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

                SELECT d.tenant_id AS tenant, d.message_id AS message, d.id AS unit, e.content_bytes AS bytes INTO target
                    FROM __SCHEMA__.email_outbox_deliveries d
                    JOIN __SCHEMA__.email_outbox e ON e.tenant_id = d.tenant_id AND e.id = d.message_id
                    WHERE d.state = 'pending' AND d.kind = ANY($1) AND d.next_attempt_at <= clock_timestamp()
                        AND d.expires_at > clock_timestamp()
                        AND (e.attachment_count = 0 OR current_setting('rystem.claim_files', true) = 'true')
                        -- Organizations whose share of the caller's attempts is taken (002).
                        AND d.tenant_id <> ALL (COALESCE(string_to_array(NULLIF(
                            current_setting('rystem.claim_skip', true), ''), ',')::uuid[], '{}'))
                        AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_sending_controls c
                            WHERE c.tenant_id = d.tenant_id AND c.paused_at IS NOT NULL)
                    ORDER BY d.next_attempt_at, e.created_at, e.id LIMIT 1 FOR UPDATE OF e, d SKIP LOCKED;
                IF NOT FOUND THEN RETURN; END IF;
                UPDATE __SCHEMA__.email_outbox_deliveries d SET state = 'leased', attempts = d.attempts + 1,
                        lease_id = gen_random_uuid(),
                        lease_until = clock_timestamp() + interval '2 minutes' + make_interval(secs => target.bytes / 262144.0)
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

        -- As schema 73, refusing content that owes a scan; the lease of the handoff allows for its transfer.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_begin(uuid, uuid, uuid, uuid, uuid, bigint, bigint, bigint)
            RETURNS TABLE (return_path_token uuid, ordinals integer[])
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            #variable_conflict use_column
            DECLARE item __SCHEMA__.email_outbox%ROWTYPE; unit __SCHEMA__.email_outbox_deliveries%ROWTYPE;
                suppressed integer[]; handed boolean; token uuid; route record; extra interval;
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
                -- Content that still owes a scan, or that a scanner found infected, does not leave (001-FR-019).
                IF item.attachment_count > 0 AND EXISTS (SELECT 1 FROM __SCHEMA__.email_outbox_attachments a
                        JOIN __SCHEMA__.email_uploads u ON u.tenant_id = a.tenant_id AND u.id = a.upload_id
                        WHERE a.tenant_id = $1 AND a.message_id = $2 AND (u.scan_verdict = 'infected'
                            OR u.scan_verdict IS DISTINCT FROM 'clean'
                                AND (SELECT p.malware_scan FROM __SCHEMA__.rystem_attachment_policy($1) p) = 'required'))
                    THEN RETURN; END IF;
                -- A second more for each 32 KiB of attachments, as their transfer takes, up to six minutes.
                extra := make_interval(secs => least(item.content_bytes / 32768.0, 360));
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
                            expires_at = clock_timestamp() + interval '10 minutes' + extra
                        WHERE x.lease_id = $4 AND x.tenant_id = $1 AND x.released_at IS NULL
                            AND x.expires_at > clock_timestamp()
                            AND __SCHEMA__.rystem_direct_address_usable(x.address_id, x.node);
                    IF NOT FOUND THEN RETURN; END IF;
                END IF;
                IF unit.lease_until <= clock_timestamp() THEN RETURN; END IF;
                token := COALESCE(unit.return_path_token, gen_random_uuid());
                UPDATE __SCHEMA__.email_outbox_deliveries d SET state = 'handing_off',
                        lease_until = clock_timestamp() + interval '7 minutes' + extra, return_path_token = token
                    WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.id = $3;
                PERFORM __SCHEMA__.rystem_delivery_refresh($1, $2);
                RETURN QUERY SELECT token, ARRAY(SELECT r.ordinal FROM __SCHEMA__.email_outbox_recipients r
                    WHERE r.tenant_id = $1 AND r.message_id = $2 AND r.delivery_id = $3 AND r.state IN ('pending', 'deferred')
                    ORDER BY r.ordinal);
            END
            $function$;

        -- As schema 48, with the failures of attachments.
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
                        WHEN bool_or(d.reason = 'attachment_rejected') THEN 'attachment_rejected'
                        WHEN bool_or(d.reason = 'message_too_large') THEN 'message_too_large'
                        WHEN bool_or(d.state = 'expired') THEN 'expired' ELSE 'permanent_failure' END AS failure
                FROM __SCHEMA__.email_outbox_deliveries d WHERE d.tenant_id = $1 AND d.message_id = $2 HAVING count(*) > 0
            )
            UPDATE __SCHEMA__.email_outbox e SET state = u.state, attempt_count = u.attempts,
                failure_code = CASE u.state WHEN 'failed' THEN u.failure WHEN 'uncertain' THEN 'handoff_unknown' END,
                completed_at = CASE WHEN u.state IN ('sent', 'failed', 'uncertain')
                    THEN COALESCE(e.completed_at, clock_timestamp()) END
            FROM units u WHERE e.tenant_id = $1 AND e.id = $2
            $function$;

        -- As schema 68, with attachments the scanner refused.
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
                    WHEN $3 = 'attachment_rejected' THEN 'attachment_rejected'
                    WHEN $3 IN ('auth_failed','not_configured','address_not_allowed','credential_unavailable','signing_unavailable',
                        'content_unavailable','content_unreadable') THEN 'transport_unavailable'
                    ELSE 'rejected' END
                WHEN 'deferred' THEN CASE
                    WHEN $3 = 'dns_failed' THEN 'dns_unavailable'
                    WHEN $3 IN ('connect_failed', 'connection_lost', 'timeout') THEN 'connection_failed'
                    WHEN $3 = 'tls_failed' THEN 'tls_policy'
                    WHEN $3 IN ('auth_failed','not_configured','address_not_allowed','credential_unavailable','signing_unavailable',
                        'content_unavailable','content_unreadable','scanner_unavailable') THEN 'transport_unavailable'
                    WHEN $2 LIKE '4.7.%' THEN 'throttled'
                    ELSE 'temporary' END
                END
            $function$;

        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_upload_resolve(uuid, uuid, uuid, uuid[]),
            __SCHEMA__.rystem_outbox_attach(), __SCHEMA__.rystem_outbox_attachments_match(uuid, uuid),
            __SCHEMA__.rystem_delivery_attachments(uuid, uuid, uuid, uuid),
            __SCHEMA__.rystem_delivery_scan_record(uuid, uuid, uuid, uuid, uuid, boolean)
            FROM PUBLIC;
        """;
}
