namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration067
{
    internal const string Sql = """
        -- Unsubscribe headers and hosted one-click unsubscribe (002-FR-043, FR-044). Fingerprint version 5.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_unsubscribe_settings (
            singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
            public_base_url text NOT NULL CHECK (public_base_url ~ '^https://[a-z0-9.-]+(:[0-9]{1,5})?$'
                AND octet_length(public_base_url) <= 260),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );
        -- Only the hash of a link's token is kept here.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_unsubscribe_tokens (
            token_hash bytea PRIMARY KEY CHECK (octet_length(token_hash) = 32),
            tenant_id uuid NOT NULL REFERENCES __SCHEMA__.tenants(id) ON DELETE CASCADE,
            sender_address text COLLATE "C" NOT NULL,
            address text COLLATE "C" NOT NULL,
            expires_at timestamptz NOT NULL
        );
        CREATE INDEX IF NOT EXISTS email_unsubscribe_tokens_expiry
            ON __SCHEMA__.email_unsubscribe_tokens(tenant_id, expires_at);
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_unsubscribes (
            tenant_id uuid NOT NULL REFERENCES __SCHEMA__.tenants(id) ON DELETE CASCADE,
            sender_address text COLLATE "C" NOT NULL,
            address text COLLATE "C" NOT NULL,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (tenant_id, sender_address, address)
        );
        REVOKE ALL ON __SCHEMA__.email_unsubscribe_settings, __SCHEMA__.email_unsubscribe_tokens,
            __SCHEMA__.email_unsubscribes FROM PUBLIC;

        ALTER TABLE __SCHEMA__.email_outbox
            ADD COLUMN IF NOT EXISTS unsubscribe_mode smallint,
            ADD COLUMN IF NOT EXISTS unsubscribe_url text,
            ADD COLUMN IF NOT EXISTS unsubscribe_mailto text;
        -- The URL may identify the recipient: it goes with the payload.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_outbox_unsubscribe_purge() RETURNS trigger
            LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF NEW.payload_purged_at IS NOT NULL THEN
                    NEW.unsubscribe_url := NULL;
                    NEW.unsubscribe_mailto := NULL;
                END IF;
                RETURN NEW;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_outbox_unsubscribe_purge() FROM PUBLIC;
        DROP TRIGGER IF EXISTS email_outbox_unsubscribe_purge ON __SCHEMA__.email_outbox;
        CREATE TRIGGER email_outbox_unsubscribe_purge BEFORE UPDATE ON __SCHEMA__.email_outbox
            FOR EACH ROW EXECUTE FUNCTION __SCHEMA__.rystem_outbox_unsubscribe_purge();

        ALTER TABLE __SCHEMA__.email_outbox
            DROP CONSTRAINT IF EXISTS email_outbox_unsubscribe,
            ADD CONSTRAINT email_outbox_unsubscribe CHECK (
                (unsubscribe_mode IS NOT NULL) = (fingerprint_version = 5)
                AND CASE WHEN unsubscribe_mode IS NULL OR payload_purged_at IS NOT NULL
                    THEN unsubscribe_url IS NULL AND unsubscribe_mailto IS NULL
                    WHEN unsubscribe_mode = 1 THEN unsubscribe_url IS NOT NULL AND unsubscribe_mailto IS NULL
                    ELSE unsubscribe_mode = 2 AND num_nonnulls(unsubscribe_url, unsubscribe_mailto) > 0 END),
            DROP CONSTRAINT IF EXISTS email_outbox_fingerprint_version_check,
            ADD CONSTRAINT email_outbox_fingerprint_version_check CHECK (fingerprint_version IN (1,2,3,4,5)),
            DROP CONSTRAINT IF EXISTS email_outbox_fingerprint_content_version,
            ADD CONSTRAINT email_outbox_fingerprint_content_version CHECK (
                payload_purged_at IS NOT NULL OR
                (fingerprint_version=1 AND html_body IS NULL) OR
                (fingerprint_version=2 AND html_body IS NOT NULL) OR
                fingerprint_version IN (3,4,5)),
            DROP CONSTRAINT IF EXISTS email_outbox_address_roles,
            ADD CONSTRAINT email_outbox_address_roles CHECK (
                (fingerprint_version<3 AND to_count IS NULL AND cc_count IS NULL AND reply_to IS NULL)
                OR (fingerprint_version IN (3,5) AND to_count IS NOT NULL AND cc_count IS NOT NULL
                    AND to_count BETWEEN 1 AND 20 AND cc_count BETWEEN 0 AND 20
                    AND (recipients IS NULL OR to_count+cc_count<=cardinality(recipients)))
                -- A submitted message may name nobody: every recipient is then a blind copy.
                OR (fingerprint_version=4 AND to_count IS NOT NULL AND cc_count IS NOT NULL AND reply_to IS NULL
                    AND to_count BETWEEN 0 AND 20 AND cc_count BETWEEN 0 AND 20
                    AND (recipients IS NULL OR to_count+cc_count<=cardinality(recipients))));

        -- As at schema 61, with the unsubscribe option (status 11 unsubscribed, 12 no public address for a hosted link).
        -- The four new arguments are optional, so earlier callers keep working; the grants move to the new signature.
        CREATE TEMPORARY TABLE rystem_grantees ON COMMIT DROP AS
            SELECT DISTINCT a.grantee FROM pg_proc p CROSS JOIN LATERAL aclexplode(p.proacl) a
            WHERE p.oid = to_regprocedure('__SCHEMA__.rystem_api_key_outbox_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[])') AND a.privilege_type = 'EXECUTE'
                AND a.grantee NOT IN (0, p.proowner);
        DROP FUNCTION IF EXISTS __SCHEMA__.rystem_api_key_outbox_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[]);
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
                OR ($18<3 AND ($19 IS NOT NULL OR $20 IS NOT NULL OR $21 IS NOT NULL))
                OR ($18 IN (3,5) AND ($19 IS NULL OR $20 IS NULL OR $19 NOT BETWEEN 1 AND 20 OR $20 NOT BETWEEN 0 AND 20
                    OR $19+$20>cardinality($14)
                    -- v3 needs at least one Cc, Bcc or Reply-To address.
                    OR ($18=3 AND $19=cardinality($14) AND $21 IS NULL)))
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
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_outbox_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],smallint,text,text,bytea) FROM PUBLIC;
        DO $grants$
        DECLARE item record;
        BEGIN
            FOR item IN SELECT r.rolname FROM rystem_grantees g JOIN pg_roles r ON r.oid = g.grantee LOOP
                EXECUTE format('GRANT EXECUTE ON FUNCTION %s TO %I', '__SCHEMA__.rystem_api_key_outbox_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],smallint,text,text,bytea)', item.rolname);
            END LOOP;
        END
        $grants$;
        DROP TABLE rystem_grantees;

        -- As at schema 58, passing the option on. Granted only where templates are enabled.
        -- The four new arguments are optional, so earlier callers keep working; the grants move to the new signature.
        CREATE TEMPORARY TABLE rystem_grantees ON COMMIT DROP AS
            SELECT DISTINCT a.grantee FROM pg_proc p CROSS JOIN LATERAL aclexplode(p.proacl) a
            WHERE p.oid = to_regprocedure('__SCHEMA__.rystem_api_key_outbox_template_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],uuid,integer,bytea)') AND a.privilege_type = 'EXECUTE'
                AND a.grantee NOT IN (0, p.proowner);
        DROP FUNCTION IF EXISTS __SCHEMA__.rystem_api_key_outbox_template_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],uuid,integer,bytea);
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_outbox_template_enqueue(
            uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],
            uuid,integer,bytea,
            smallint DEFAULT NULL,text DEFAULT NULL,text DEFAULT NULL,bytea DEFAULT NULL)
        RETURNS TABLE (status integer,message_id uuid,version integer)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE prior __SCHEMA__.email_outbox%ROWTYPE; accepted record;
        BEGIN
            IF $12 IS NULL OR $22 IS NULL OR $23 IS NULL OR $23<1 OR $24 IS NULL OR octet_length($24)<>32
                THEN RETURN QUERY SELECT 0,NULL::uuid,NULL::integer; RETURN; END IF;
            PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id=$1 AND t.active FOR UPDATE;
            IF NOT FOUND OR NOT __SCHEMA__.rystem_api_key_send_current($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)
                THEN RETURN QUERY SELECT 0,NULL::uuid,NULL::integer; RETURN; END IF;
            -- Again under the lock: another first request may have won.
            SELECT * INTO prior FROM __SCHEMA__.email_outbox e
                WHERE e.tenant_id=$1 AND e.key_id=$2 AND e.idempotency_key=$12 COLLATE "C";
            IF FOUND THEN
                IF prior.request_fingerprint=$24 AND prior.sender_id=$3 AND prior.domain_id=$4
                    AND prior.sender_address=$5 COLLATE "C" AND prior.domain_name=$6 COLLATE "C"
                    THEN RETURN QUERY SELECT 2,prior.id,prior.template_version;
                    ELSE RETURN QUERY SELECT 3,NULL::uuid,NULL::integer;
                END IF;
                RETURN;
            END IF;
            IF NOT __SCHEMA__.email_template_usable($1,$2,$3,$22,$23)
                THEN RETURN QUERY SELECT 8,NULL::uuid,NULL::integer; RETURN; END IF;
            SELECT e.status AS outcome,e.message_id AS id INTO accepted FROM __SCHEMA__.rystem_api_key_outbox_enqueue(
                $1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15,$16,$17,$18,$19,$20,$21,$25,$26,$27,$28) e;
            IF accepted.outcome=1 THEN
                UPDATE __SCHEMA__.email_outbox SET request_fingerprint=$24,template_id=$22,template_version=$23,template_locale=''
                    WHERE tenant_id=$1 AND id=accepted.id;
            END IF;
            RETURN QUERY SELECT accepted.outcome,accepted.id,CASE WHEN accepted.outcome=1 THEN $23 END;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_outbox_template_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],uuid,integer,bytea,smallint,text,text,bytea) FROM PUBLIC;
        DO $grants$
        DECLARE item record;
        BEGIN
            FOR item IN SELECT r.rolname FROM rystem_grantees g JOIN pg_roles r ON r.oid = g.grantee LOOP
                EXECUTE format('GRANT EXECUTE ON FUNCTION %s TO %I', '__SCHEMA__.rystem_api_key_outbox_template_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],uuid,integer,bytea,smallint,text,text,bytea)', item.rolname);
            END LOOP;
        END
        $grants$;
        DROP TABLE rystem_grantees;

        -- What the public API needs for links: where they point, and recording a click. Unknown and expired links
        -- answer like valid ones.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_unsubscribe_base() RETURNS text
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$ SELECT s.public_base_url FROM __SCHEMA__.email_unsubscribe_settings s $function$;
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_unsubscribe(bytea) RETURNS void
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE item record;
            BEGIN
                SELECT k.tenant_id, k.sender_address, k.address INTO item FROM __SCHEMA__.email_unsubscribe_tokens k
                    WHERE k.token_hash = $1 AND k.expires_at > clock_timestamp();
                IF NOT FOUND THEN RETURN; END IF;
                -- The organization first, as acceptance does: a message is either before the unsubscribe or refused.
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = item.tenant_id FOR UPDATE;
                INSERT INTO __SCHEMA__.email_unsubscribes(tenant_id, sender_address, address)
                    VALUES (item.tenant_id, item.sender_address, item.address) ON CONFLICT DO NOTHING;
            END
            $function$;

        -- tenant, message, unit, lease: the option of the claimed message.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_unsubscribe(uuid, uuid, uuid, uuid)
            RETURNS TABLE (mode smallint, url text, mailto text)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT e.unsubscribe_mode, e.unsubscribe_url, e.unsubscribe_mailto
            FROM __SCHEMA__.email_outbox_deliveries d
            JOIN __SCHEMA__.email_outbox e ON e.tenant_id = d.tenant_id AND e.id = d.message_id
            WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.id = $3 AND d.lease_id = $4
                AND e.unsubscribe_mode IS NOT NULL
            $function$;

        -- The organization's list, by sender then address. The application locks the administrator first.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_unsubscribe_list(uuid, uuid, bigint, text, text, integer)
            RETURNS TABLE (sender_address text, address text, created_at timestamptz)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT u.sender_address, u.address, u.created_at FROM __SCHEMA__.email_unsubscribes u
            WHERE u.tenant_id = $1 AND __SCHEMA__.rystem_transport_admin($1, $2, $3)
                AND ($4 IS NULL OR (u.sender_address, u.address) > ($4 COLLATE "C", $5 COLLATE "C"))
            ORDER BY u.sender_address, u.address LIMIT LEAST(GREATEST($6, 1), 100)
            $function$;
        -- 0 forbidden, 1 removed, 2 not on the list.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_unsubscribe_remove(uuid, uuid, bigint, text, text) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF NOT __SCHEMA__.rystem_transport_admin($1, $2, $3) THEN RETURN 0; END IF;
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 FOR UPDATE;
                DELETE FROM __SCHEMA__.email_unsubscribes u
                    WHERE u.tenant_id = $1 AND u.sender_address = $4 COLLATE "C" AND u.address = $5 COLLATE "C";
                IF NOT FOUND THEN RETURN 2; END IF;
                -- No address in the audit.
                INSERT INTO __SCHEMA__.email_transport_audit (tenant_id, actor_tenant_id, actor_administrator_id, action)
                    VALUES ($1, $1, $2, 'unsubscribe.removed');
                RETURN 1;
            END
            $function$;

        ALTER TABLE __SCHEMA__.email_transport_audit
            DROP CONSTRAINT IF EXISTS email_transport_audit_action_check,
            ADD CONSTRAINT email_transport_audit_action_check CHECK (action IN ('transport.saved', 'transport.tested',
                'policy.saved', 'platform_relay.saved', 'platform_relay.tested', 'message.test_sent',
                'direct.settings_saved', 'direct.enabled', 'direct.disabled', 'direct.address_saved',
                'direct.preflight_requested', 'direct.paused', 'direct.resumed',
                'unsubscribe.removed', 'unsubscribe.settings_saved'));

        -- The public address of hosted links, for the platform administrator.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_unsubscribe_read(uuid, uuid, bigint) RETURNS jsonb
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT jsonb_build_object('publicBaseUrl',
                (SELECT s.public_base_url FROM __SCHEMA__.email_unsubscribe_settings s))
            WHERE __SCHEMA__.rystem_platform_admin($1, $2, $3)
            $function$;
        -- 0 forbidden, 1 saved. An empty address removes the setting.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_unsubscribe_save(uuid, uuid, bigint, text) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF NOT __SCHEMA__.rystem_platform_admin($1, $2, $3) THEN RETURN 0; END IF;
                IF $4 IS NULL THEN
                    DELETE FROM __SCHEMA__.email_unsubscribe_settings;
                ELSE
                    INSERT INTO __SCHEMA__.email_unsubscribe_settings(public_base_url) VALUES ($4)
                        ON CONFLICT (singleton) DO UPDATE SET public_base_url = $4, updated_at = clock_timestamp();
                END IF;
                INSERT INTO __SCHEMA__.email_transport_audit (actor_tenant_id, actor_administrator_id, action)
                    VALUES ($1, $2, 'unsubscribe.settings_saved');
                RETURN 1;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_unsubscribe_base(), __SCHEMA__.rystem_api_key_unsubscribe(bytea),
            __SCHEMA__.rystem_delivery_unsubscribe(uuid, uuid, uuid, uuid),
            __SCHEMA__.rystem_unsubscribe_list(uuid, uuid, bigint, text, text, integer),
            __SCHEMA__.rystem_unsubscribe_remove(uuid, uuid, bigint, text, text),
            __SCHEMA__.rystem_platform_unsubscribe_read(uuid, uuid, bigint),
            __SCHEMA__.rystem_platform_unsubscribe_save(uuid, uuid, bigint, text) FROM PUBLIC;
        """;
}
