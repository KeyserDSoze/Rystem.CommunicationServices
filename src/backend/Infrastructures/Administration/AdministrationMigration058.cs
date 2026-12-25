namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration058
{
    internal const string Sql = """
        -- Templated mail (feature 011): an outbox row is rendered content like any other. These columns only record
        -- which request produced it, so that a replay is recognized without reading the template.
        ALTER TABLE __SCHEMA__.email_outbox ADD COLUMN IF NOT EXISTS request_fingerprint bytea,
            ADD COLUMN IF NOT EXISTS template_id uuid,
            ADD COLUMN IF NOT EXISTS template_version integer,
            ADD COLUMN IF NOT EXISTS template_locale text;
        ALTER TABLE __SCHEMA__.email_outbox DROP CONSTRAINT IF EXISTS email_outbox_template,
            ADD CONSTRAINT email_outbox_template CHECK (
                num_nonnulls(request_fingerprint, template_id, template_version, template_locale) IN (0, 4)
                AND (request_fingerprint IS NULL OR octet_length(request_fingerprint) = 32
                    AND template_version >= 1 AND length(template_locale) <= 35));

        -- Same signature as schema 48, so the enqueue grant is kept. A templated message never answers an inline request.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_outbox_enqueue(
            uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[])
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
                OR $18 IS NULL OR $18 NOT IN (1,2,3)
                OR ($18=1 AND $17 IS NOT NULL) OR ($18=2 AND $17 IS NULL)
                OR ($18<3 AND ($19 IS NOT NULL OR $20 IS NOT NULL OR $21 IS NOT NULL))
                OR ($18=3 AND ($19 IS NULL OR $20 IS NULL OR $19 NOT BETWEEN 1 AND 20 OR $20 NOT BETWEEN 0 AND 20
                    OR $19+$20>cardinality($14)
                    -- v3 needs at least one Cc, Bcc or Reply-To address.
                    OR ($19=cardinality($14) AND $21 IS NULL)))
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
                            AND prior.reply_to IS NOT DISTINCT FROM $21 COLLATE "C"))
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
                    OR c.selected_kind=2 AND COALESCE(p.allow_tenant_relay,true) AND c.relay_secret IS NOT NULL);
            IF NOT FOUND THEN RETURN QUERY SELECT 7,NULL::uuid; RETURN; END IF;
            IF EXISTS (SELECT 1 FROM __SCHEMA__.email_bounce_holds h WHERE h.tenant_id=$1)
                THEN RETURN QUERY SELECT 5,NULL::uuid; RETURN; END IF;
            IF EXISTS (SELECT 1 FROM __SCHEMA__.email_recipient_suppressions s
                WHERE s.tenant_id=$1 AND s.address=ANY(ARRAY(SELECT lower(v.address COLLATE "C") FROM unnest($14) AS v(address))))
                THEN RETURN QUERY SELECT 6,NULL::uuid; RETURN; END IF;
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
                fingerprint_version,recipients,subject,text_body,html_body,to_count,cc_count,reply_to,from_display_name)
                VALUES ($1,new_id,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$18,$14,$15,$16,$17,$19,$20,$21,
                    -- The name in force at acceptance; a later rename does not change this message.
                    (SELECT s.display_name FROM __SCHEMA__.email_senders s WHERE s.tenant_id=$1 AND s.id=$3));
            INSERT INTO __SCHEMA__.email_outbox_deliveries(tenant_id,message_id,id,kind,expires_at)
                VALUES ($1,new_id,unit_id,selected,clock_timestamp()+make_interval(hours=>window_hours));
            INSERT INTO __SCHEMA__.email_outbox_recipients(tenant_id,message_id,ordinal,delivery_id)
                SELECT $1,new_id,g.ordinal,unit_id FROM generate_subscripts($14,1) AS g(ordinal);
            RETURN QUERY SELECT 1,new_id;
        END
        $function$;

        -- Whether this sender and key may use this version now. A key inherits the permission of those it replaced.
        CREATE OR REPLACE FUNCTION __SCHEMA__.email_template_usable(uuid, uuid, uuid, uuid, integer)
        RETURNS boolean LANGUAGE sql SET search_path = pg_catalog, pg_temp AS $function$
            SELECT EXISTS (
                SELECT 1 FROM __SCHEMA__.email_templates t JOIN __SCHEMA__.email_template_versions v
                    ON v.tenant_id = t.tenant_id AND v.template_id = t.id AND v.number = $5
                WHERE t.tenant_id = $1 AND t.id = $4 AND NOT t.archived AND v.state = 'published'
                    AND (t.all_senders OR EXISTS (SELECT 1 FROM __SCHEMA__.email_template_senders s
                        WHERE s.tenant_id = $1 AND s.template_id = $4 AND s.sender_id = $3))
                    AND (t.all_keys OR EXISTS (
                        WITH RECURSIVE lineage(id, depth) AS (
                            SELECT $2, 0
                            UNION ALL
                            SELECT k.id, l.depth + 1 FROM lineage l JOIN __SCHEMA__.email_api_keys k
                                ON k.tenant_id = $1 AND k.replaced_by = l.id WHERE l.depth < 100)
                        SELECT 1 FROM lineage l JOIN __SCHEMA__.email_template_keys a
                            ON a.tenant_id = $1 AND a.template_id = $4 AND a.key_id = l.id)));
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.email_template_usable(uuid, uuid, uuid, uuid, integer) FROM PUBLIC;

        -- Decided before any template is read. Status 9 means the idempotency key is unused.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_outbox_template_replay(
            uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea)
        RETURNS TABLE (status integer,message_id uuid,version integer)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE prior __SCHEMA__.email_outbox%ROWTYPE;
        BEGIN
            IF $12 IS NULL OR $12 COLLATE "C" !~ '^[A-Za-z0-9._-]{1,128}$' OR $13 IS NULL OR octet_length($13)<>32
                THEN RETURN QUERY SELECT 0,NULL::uuid,NULL::integer; RETURN; END IF;
            PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id=$1 AND t.active FOR UPDATE;
            IF NOT FOUND OR NOT __SCHEMA__.rystem_api_key_send_current($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)
                THEN RETURN QUERY SELECT 0,NULL::uuid,NULL::integer; RETURN; END IF;
            SELECT * INTO prior FROM __SCHEMA__.email_outbox e
                WHERE e.tenant_id=$1 AND e.key_id=$2 AND e.idempotency_key=$12 COLLATE "C";
            IF NOT FOUND THEN RETURN QUERY SELECT 9,NULL::uuid,NULL::integer;
            ELSIF prior.request_fingerprint=$13 AND prior.sender_id=$3 AND prior.domain_id=$4
                AND prior.sender_address=$5 COLLATE "C" AND prior.domain_name=$6 COLLATE "C"
                THEN RETURN QUERY SELECT 2,prior.id,prior.template_version;
            ELSE RETURN QUERY SELECT 3,NULL::uuid,NULL::integer;
            END IF;
        END
        $function$;

        -- The content of the requested or current version, and no row when it may not be used.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_outbox_template_read(
            uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,uuid,integer)
        RETURNS TABLE (version integer,subject text,html_body text,text_body text)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        BEGIN
            PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id=$1 AND t.active FOR SHARE;
            IF NOT FOUND OR NOT __SCHEMA__.rystem_api_key_send_current($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)
                THEN RETURN; END IF;
            RETURN QUERY SELECT c.number,c.subject,c.html_body,c.text_body
                FROM __SCHEMA__.email_templates t JOIN __SCHEMA__.email_template_contents c
                    ON c.tenant_id=t.tenant_id AND c.template_id=t.id
                        AND c.number=COALESCE($13,t.current_version) AND c.locale=''
                WHERE t.tenant_id=$1 AND t.id=$12 AND __SCHEMA__.email_template_usable($1,$2,$3,t.id,c.number);
        END
        $function$;

        -- The inline arguments, then template, version and request fingerprint. Status 8: no longer usable.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_outbox_template_enqueue(
            uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],
            uuid,integer,bytea)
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
                $1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15,$16,$17,$18,$19,$20,$21) e;
            IF accepted.outcome=1 THEN
                UPDATE __SCHEMA__.email_outbox SET request_fingerprint=$24,template_id=$22,template_version=$23,template_locale=''
                    WHERE tenant_id=$1 AND id=accepted.id;
            END IF;
            RETURN QUERY SELECT accepted.outcome,accepted.id,CASE WHEN accepted.outcome=1 THEN $23 END;
        END
        $function$;
        REVOKE ALL ON FUNCTION
            __SCHEMA__.rystem_api_key_outbox_template_replay(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea),
            __SCHEMA__.rystem_api_key_outbox_template_read(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,uuid,integer),
            __SCHEMA__.rystem_api_key_outbox_template_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],uuid,integer,bytea)
            FROM PUBLIC;
        """;
}
