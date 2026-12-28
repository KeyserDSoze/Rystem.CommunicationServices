namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration078
{
    internal const string Sql = """
        -- Staged attachment uploads and the messages that refer to them (001-US-02, ADR 0282). Bytes are in object
        -- storage; a row holds what was declared, the digest that fingerprints it and the state of its content.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_uploads (
            tenant_id uuid NOT NULL REFERENCES __SCHEMA__.tenants(id) ON DELETE CASCADE,
            id uuid NOT NULL,
            key_id uuid NOT NULL,
            sender_id uuid NOT NULL,
            -- Null once a later attempt took the key over: the old object still has to be removed.
            idempotency_key text CHECK (idempotency_key ~ '^[A-Za-z0-9._-]{1,128}$'),
            request_sha256 bytea NOT NULL CHECK (octet_length(request_sha256) = 32),
            -- Erased with the content; the descriptor digest keeps a replayed send recognizable.
            file_name text CHECK (octet_length(file_name) BETWEEN 1 AND 255),
            media_type text NOT NULL CHECK (length(media_type) <= 255),
            length bigint NOT NULL CHECK (length BETWEEN 1 AND 52428800),
            content_sha256 text NOT NULL CHECK (content_sha256 ~ '^[0-9a-f]{64}$'),
            descriptor_sha256 bytea NOT NULL CHECK (octet_length(descriptor_sha256) = 32),
            envelope bytea CHECK (octet_length(envelope) <= 256),
            state text NOT NULL DEFAULT 'receiving' CHECK (state IN ('receiving','ready','rejected','deleted','expired')),
            scan_verdict text CHECK (scan_verdict IN ('clean','not_scanned','infected')),
            scanned_at timestamptz,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            receive_until timestamptz NOT NULL,
            expires_at timestamptz NOT NULL,
            claimed_until timestamptz,
            content_deleted_at timestamptz,
            PRIMARY KEY (tenant_id, id),
            UNIQUE (tenant_id, key_id, idempotency_key),
            CHECK (state <> 'ready' OR envelope IS NOT NULL AND scan_verdict IS NOT DISTINCT FROM 'clean'
                OR envelope IS NOT NULL AND scan_verdict IS NOT DISTINCT FROM 'not_scanned')
        );
        CREATE INDEX IF NOT EXISTS email_uploads_live ON __SCHEMA__.email_uploads(tenant_id)
            WHERE content_deleted_at IS NULL;
        CREATE INDEX IF NOT EXISTS email_uploads_expiry ON __SCHEMA__.email_uploads(expires_at);

        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_outbox_attachments (
            tenant_id uuid NOT NULL,
            message_id uuid NOT NULL,
            ordinal smallint NOT NULL CHECK (ordinal BETWEEN 1 AND 20),
            upload_id uuid NOT NULL,
            PRIMARY KEY (tenant_id, message_id, ordinal),
            UNIQUE (tenant_id, message_id, upload_id),
            FOREIGN KEY (tenant_id, message_id) REFERENCES __SCHEMA__.email_outbox(tenant_id, id) ON DELETE CASCADE,
            FOREIGN KEY (tenant_id, upload_id) REFERENCES __SCHEMA__.email_uploads(tenant_id, id)
        );
        CREATE INDEX IF NOT EXISTS email_outbox_attachments_upload
            ON __SCHEMA__.email_outbox_attachments(tenant_id, upload_id);

        REVOKE ALL ON __SCHEMA__.email_uploads, __SCHEMA__.email_outbox_attachments FROM PUBLIC;
        ALTER TABLE __SCHEMA__.email_uploads ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.email_uploads;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_uploads
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        ALTER TABLE __SCHEMA__.email_outbox_attachments ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.email_outbox_attachments;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_outbox_attachments
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);

        -- Whether a message still needs the content of this upload: until its payload is purged (001-FR-018).
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_upload_needed(uuid, uuid) RETURNS boolean
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT EXISTS (SELECT 1 FROM __SCHEMA__.email_outbox_attachments a
                JOIN __SCHEMA__.email_outbox e ON e.tenant_id = a.tenant_id AND e.id = a.message_id
                WHERE a.tenant_id = $1 AND a.upload_id = $2 AND e.payload_purged_at IS NULL)
            $function$;

        -- The fence of the key and sender (11), the idempotency key, the request digest, the new upload ID, media
        -- type, file name, length, content digest, descriptor digest and lifetime in hours.
        -- Status: 0 denied, 1 reserved, 2 an exact repeat, 3 the key was used for another file, 4 still being
        -- received, 5 attachments off, 6 larger than the organization allows, 7 quota full, 9 found infected before.
        -- A repeat of an upload a message refers to is answered with it, whatever its state.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_upload_reserve(uuid, uuid, uuid, uuid, text, text, bigint,
            bigint, bigint, uuid, bigint, text, bytea, uuid, text, text, bigint, text, bytea, integer)
            RETURNS TABLE (status integer, upload uuid, upload_state text, verdict text, expires timestamptz, octets bigint,
                digest text, scan_required boolean)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE prior __SCHEMA__.email_uploads%ROWTYPE; policy record; staged record; retained bigint;
                moment timestamptz;
            BEGIN
                IF $12 IS NULL OR $12 COLLATE "C" !~ '^[A-Za-z0-9._-]{1,128}$' OR $13 IS NULL OR $14 IS NULL
                    OR $17 IS NULL OR $20 IS NULL OR $20 NOT BETWEEN 1 AND 72 THEN
                    RETURN QUERY SELECT 0, NULL::uuid, NULL::text, NULL::text, NULL::timestamptz, NULL::bigint, NULL::text,
                        false;
                    RETURN;
                END IF;
                -- The tenant lock of every enqueue, so quotas are counted one reservation at a time.
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 AND t.active FOR UPDATE;
                IF NOT FOUND OR NOT __SCHEMA__.rystem_api_key_send_current($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11) THEN
                    RETURN QUERY SELECT 0, NULL::uuid, NULL::text, NULL::text, NULL::timestamptz, NULL::bigint, NULL::text,
                        false;
                    RETURN;
                END IF;
                moment := clock_timestamp();
                SELECT p.* INTO policy FROM __SCHEMA__.rystem_attachment_policy($1) p;
                SELECT u.* INTO prior FROM __SCHEMA__.email_uploads u
                    WHERE u.tenant_id = $1 AND u.key_id = $2 AND u.idempotency_key = $12 COLLATE "C" FOR UPDATE;
                IF FOUND THEN
                    IF prior.request_sha256 <> $13 THEN
                        RETURN QUERY SELECT 3, NULL::uuid, NULL::text, NULL::text, NULL::timestamptz, NULL::bigint,
                            NULL::text, false;
                        RETURN;
                    END IF;
                    IF prior.state = 'receiving' AND prior.receive_until > moment THEN
                        RETURN QUERY SELECT 4, prior.id, prior.state, NULL::text, prior.expires_at, prior.length,
                            prior.content_sha256, false;
                        RETURN;
                    END IF;
                    IF prior.state = 'rejected' AND prior.expires_at > moment THEN
                        RETURN QUERY SELECT 9, prior.id, prior.state, prior.scan_verdict, prior.expires_at, prior.length,
                            prior.content_sha256, false;
                        RETURN;
                    END IF;
                    IF prior.state = 'ready' AND prior.expires_at > moment OR
                        prior.state IN ('ready','expired','deleted') AND EXISTS (SELECT 1
                            FROM __SCHEMA__.email_outbox_attachments a WHERE a.tenant_id = $1 AND a.upload_id = prior.id) THEN
                        RETURN QUERY SELECT 2, prior.id,
                            CASE WHEN prior.state = 'ready' AND prior.expires_at <= moment THEN 'expired'
                                ELSE prior.state END,
                            prior.scan_verdict, prior.expires_at, prior.length, prior.content_sha256, false;
                        RETURN;
                    END IF;
                    UPDATE __SCHEMA__.email_uploads u SET idempotency_key = NULL,
                            state = CASE WHEN u.state = 'receiving' THEN 'deleted' ELSE u.state END
                        WHERE u.tenant_id = $1 AND u.id = prior.id;
                END IF;
                IF policy.max_attachments = 0 THEN
                    RETURN QUERY SELECT 5, NULL::uuid, NULL::text, NULL::text, NULL::timestamptz, NULL::bigint, NULL::text,
                        false;
                    RETURN;
                END IF;
                IF $17 > policy.max_attachment_bytes THEN
                    RETURN QUERY SELECT 6, NULL::uuid, NULL::text, NULL::text, NULL::timestamptz, NULL::bigint, NULL::text,
                        false;
                    RETURN;
                END IF;
                -- What waits to be used, of which each key may hold half, and everything whose content is still stored.
                SELECT count(*) AS files, COALESCE(sum(u.length), 0) AS octets,
                        count(*) FILTER (WHERE u.key_id = $2) AS key_files,
                        COALESCE(sum(u.length) FILTER (WHERE u.key_id = $2), 0) AS key_octets
                    INTO staged FROM __SCHEMA__.email_uploads u
                    WHERE u.tenant_id = $1 AND u.content_deleted_at IS NULL AND u.expires_at > moment
                        AND (u.state = 'ready' OR u.state = 'receiving' AND u.receive_until > moment)
                        AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_outbox_attachments a
                            WHERE a.tenant_id = u.tenant_id AND a.upload_id = u.id);
                SELECT COALESCE(sum(u.length), 0) INTO retained FROM __SCHEMA__.email_uploads u
                    WHERE u.tenant_id = $1 AND u.content_deleted_at IS NULL;
                IF staged.files >= 200 OR staged.octets + $17 > 1073741824 OR retained + $17 > 10737418240
                    OR staged.key_files >= 100 OR staged.key_octets + $17 > 536870912 THEN
                    RETURN QUERY SELECT 7, NULL::uuid, NULL::text, NULL::text, NULL::timestamptz, NULL::bigint, NULL::text,
                        false;
                    RETURN;
                END IF;
                INSERT INTO __SCHEMA__.email_uploads(tenant_id, id, key_id, sender_id, idempotency_key, request_sha256,
                        file_name, media_type, length, content_sha256, descriptor_sha256, receive_until, expires_at)
                    VALUES ($1, $14, $2, $3, $12, $13, $16, $15, $17, $18, $19, moment + interval '15 minutes',
                        moment + make_interval(hours => $20));
                RETURN QUERY SELECT 1, $14, 'receiving'::text, NULL::text, moment + make_interval(hours => $20), $17, $18,
                    policy.malware_scan = 'required';
            END
            $function$;

        -- organization, upload, envelope, verdict. 1 ready; 0 when the upload was deleted or took too long.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_upload_complete(uuid, uuid, bytea, text) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF $3 IS NULL OR $4 IS NULL OR $4 NOT IN ('clean','not_scanned') THEN RETURN 0; END IF;
                UPDATE __SCHEMA__.email_uploads u SET state = 'ready', envelope = $3, scan_verdict = $4,
                        scanned_at = CASE WHEN $4 = 'clean' THEN clock_timestamp() END
                    WHERE u.tenant_id = $1 AND u.id = $2 AND u.state = 'receiving' AND u.receive_until > clock_timestamp();
                IF FOUND THEN RETURN 1; END IF;
                RETURN 0;
            END
            $function$;

        -- The scanner found it infected: kept until it expires so a repeat is told, never usable.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_upload_reject(uuid, uuid) RETURNS void
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            UPDATE __SCHEMA__.email_uploads u SET state = 'rejected', scan_verdict = 'infected', scanned_at = clock_timestamp()
                WHERE u.tenant_id = $1 AND u.id = $2 AND u.state = 'receiving'
            $function$;

        -- A failed attempt: forgotten when its object is gone, otherwise left for cleanup without the key. 1 when the
        -- record was such an attempt; 0 when it is not, as after a completion whose answer was lost: its object stays.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_upload_release(uuid, uuid, boolean) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF $3 THEN
                    DELETE FROM __SCHEMA__.email_uploads u WHERE u.tenant_id = $1 AND u.id = $2
                        AND u.state IN ('receiving','deleted') AND u.scan_verdict IS NULL;
                ELSE
                    UPDATE __SCHEMA__.email_uploads u SET state = 'deleted', idempotency_key = NULL,
                            expires_at = clock_timestamp()
                        WHERE u.tenant_id = $1 AND u.id = $2 AND u.state IN ('receiving','deleted')
                            AND u.scan_verdict IS NULL;
                END IF;
                IF FOUND THEN RETURN 1; END IF;
                RETURN 0;
            END
            $function$;

        -- organization, key, upload: what its owner may see.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_upload_read(uuid, uuid, uuid)
            RETURNS TABLE (upload_state text, octets bigint, digest text, verdict text, expires timestamptz)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT CASE WHEN u.state = 'ready' AND u.expires_at <= clock_timestamp()
                        OR u.state = 'receiving' AND u.receive_until <= clock_timestamp() THEN 'expired'
                    ELSE u.state END, u.length, u.content_sha256, u.scan_verdict, u.expires_at
                FROM __SCHEMA__.email_uploads u
                WHERE u.tenant_id = $1 AND u.key_id = $2 AND u.id = $3
                    AND EXISTS (SELECT 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 AND t.active)
            $function$;

        -- No new message may refer to it; what accepted messages refer to stays for them. 1 done, 0 not the caller's.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_upload_delete(uuid, uuid, uuid) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                UPDATE __SCHEMA__.email_uploads u SET state = 'deleted'
                    WHERE u.tenant_id = $1 AND u.key_id = $2 AND u.id = $3
                        AND EXISTS (SELECT 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 AND t.active);
                IF FOUND THEN RETURN 1; END IF;
                RETURN 0;
            END
            $function$;

        -- Content to delete from the store: abandoned, refused, deleted and expired uploads no message still needs.
        -- Rows whose content is gone, that nothing refers to and that expired, are removed on the way.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_content_retention_claim(integer)
            RETURNS TABLE (tenant uuid, upload uuid)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE moment timestamptz := clock_timestamp(); item record;
            BEGIN
                DELETE FROM __SCHEMA__.email_uploads d WHERE (d.tenant_id, d.id) IN (
                    SELECT u.tenant_id, u.id FROM __SCHEMA__.email_uploads u
                        WHERE u.content_deleted_at IS NOT NULL AND u.expires_at <= moment
                            AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_outbox_attachments a
                                WHERE a.tenant_id = u.tenant_id AND a.upload_id = u.id)
                        ORDER BY u.expires_at LIMIT 1000 FOR UPDATE SKIP LOCKED);
                FOR item IN SELECT u.tenant_id, u.id FROM __SCHEMA__.email_uploads u
                    WHERE u.content_deleted_at IS NULL AND (u.claimed_until IS NULL OR u.claimed_until <= moment)
                        AND (u.state IN ('rejected','deleted','expired')
                            OR u.state = 'receiving' AND u.receive_until <= moment
                            OR u.state = 'ready' AND u.expires_at <= moment)
                        AND NOT __SCHEMA__.rystem_upload_needed(u.tenant_id, u.id)
                    ORDER BY u.expires_at LIMIT least(greatest($1, 1), 100) FOR UPDATE SKIP LOCKED
                LOOP
                    -- A send that committed before the row was locked is seen by this new statement.
                    CONTINUE WHEN __SCHEMA__.rystem_upload_needed(item.tenant_id, item.id);
                    UPDATE __SCHEMA__.email_uploads u SET claimed_until = moment + interval '5 minutes',
                            state = CASE u.state WHEN 'ready' THEN 'expired' WHEN 'receiving' THEN 'deleted' ELSE u.state END,
                            idempotency_key = CASE WHEN u.state = 'receiving' THEN NULL ELSE u.idempotency_key END
                        WHERE u.tenant_id = item.tenant_id AND u.id = item.id;
                    tenant := item.tenant_id;
                    upload := item.id;
                    RETURN NEXT;
                END LOOP;
            END
            $function$;

        -- The object is gone: the file name and the wrapped data key go with it.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_content_retention_confirm(uuid, uuid) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                UPDATE __SCHEMA__.email_uploads u SET content_deleted_at = clock_timestamp(), file_name = NULL,
                        envelope = NULL, claimed_until = NULL
                    WHERE u.tenant_id = $1 AND u.id = $2 AND u.content_deleted_at IS NULL
                        AND u.state IN ('rejected','deleted','expired') AND NOT __SCHEMA__.rystem_upload_needed($1, $2);
                IF FOUND THEN RETURN 1; END IF;
                RETURN 0;
            END
            $function$;

        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_upload_needed(uuid, uuid),
            __SCHEMA__.rystem_api_key_upload_reserve(uuid, uuid, uuid, uuid, text, text, bigint, bigint, bigint, uuid,
                bigint, text, bytea, uuid, text, text, bigint, text, bytea, integer),
            __SCHEMA__.rystem_api_key_upload_complete(uuid, uuid, bytea, text),
            __SCHEMA__.rystem_api_key_upload_reject(uuid, uuid),
            __SCHEMA__.rystem_api_key_upload_release(uuid, uuid, boolean),
            __SCHEMA__.rystem_api_key_upload_read(uuid, uuid, uuid),
            __SCHEMA__.rystem_api_key_upload_delete(uuid, uuid, uuid),
            __SCHEMA__.rystem_content_retention_claim(integer),
            __SCHEMA__.rystem_content_retention_confirm(uuid, uuid)
            FROM PUBLIC;
        """;
}
