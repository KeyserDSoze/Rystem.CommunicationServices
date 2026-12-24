namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration039
{
    internal const string Sql = """
        -- recipients keeps every envelope recipient in To, Cc, Bcc order, so suppression, bounce and feedback
        -- functions apply unchanged. Null counts mean that all recipients are To.
        ALTER TABLE __SCHEMA__.email_outbox
            ADD COLUMN IF NOT EXISTS to_count integer,
            ADD COLUMN IF NOT EXISTS cc_count integer,
            ADD COLUMN IF NOT EXISTS reply_to text[] COLLATE "C",
            DROP CONSTRAINT IF EXISTS email_outbox_fingerprint_version_check,
            ADD CONSTRAINT email_outbox_fingerprint_version_check CHECK (fingerprint_version IN (1,2,3)),
            DROP CONSTRAINT IF EXISTS email_outbox_fingerprint_content_version,
            DROP CONSTRAINT IF EXISTS email_outbox_address_roles,
            DROP CONSTRAINT IF EXISTS email_outbox_reply_to,
            DROP CONSTRAINT IF EXISTS outbox_payload_retention,
            ADD CONSTRAINT outbox_payload_retention CHECK (
                (payload_purged_at IS NULL AND recipients IS NOT NULL AND subject IS NOT NULL
                    AND (text_body IS NOT NULL OR html_body IS NOT NULL))
                OR (payload_purged_at IS NOT NULL AND state IN ('sent','failed','uncertain')
                    AND recipients IS NULL AND reply_to IS NULL AND subject IS NULL
                    AND text_body IS NULL AND html_body IS NULL)),
            ADD CONSTRAINT email_outbox_fingerprint_content_version CHECK (
                payload_purged_at IS NOT NULL OR
                (fingerprint_version=1 AND html_body IS NULL) OR
                (fingerprint_version=2 AND html_body IS NOT NULL) OR
                fingerprint_version=3),
            ADD CONSTRAINT email_outbox_address_roles CHECK (
                (fingerprint_version<3 AND to_count IS NULL AND cc_count IS NULL AND reply_to IS NULL)
                OR (fingerprint_version=3 AND to_count IS NOT NULL AND cc_count IS NOT NULL
                    AND to_count BETWEEN 1 AND 20 AND cc_count BETWEEN 0 AND 20
                    AND (recipients IS NULL OR to_count+cc_count<=cardinality(recipients)))),
            ADD CONSTRAINT email_outbox_reply_to CHECK (
                reply_to IS NULL OR (array_ndims(reply_to)=1 AND cardinality(reply_to) BETWEEN 1 AND 5));

        DROP FUNCTION IF EXISTS __SCHEMA__.rystem_api_key_outbox_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer);
        DROP FUNCTION IF EXISTS __SCHEMA__.rystem_api_key_outbox_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[]);
        CREATE FUNCTION __SCHEMA__.rystem_api_key_outbox_enqueue(
            uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[])
        RETURNS TABLE (status integer,message_id uuid)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE prior __SCHEMA__.email_outbox%ROWTYPE; admission integer; new_id uuid;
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
                IF prior.fingerprint=$13 AND prior.fingerprint_version=$18 AND prior.sender_id=$3 AND prior.domain_id=$4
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
            IF EXISTS (SELECT 1 FROM __SCHEMA__.email_bounce_holds h WHERE h.tenant_id=$1)
                THEN RETURN QUERY SELECT 5,NULL::uuid; RETURN; END IF;
            IF EXISTS (SELECT 1 FROM __SCHEMA__.email_recipient_suppressions s
                WHERE s.tenant_id=$1 AND s.address=ANY(ARRAY(SELECT lower(v.address COLLATE "C") FROM unnest($14) AS v(address))))
                THEN RETURN QUERY SELECT 6,NULL::uuid; RETURN; END IF;
            IF (SELECT count(*) FROM __SCHEMA__.email_outbox e WHERE e.tenant_id=$1)>=10000
                THEN RETURN QUERY SELECT 5,NULL::uuid; RETURN; END IF;
            admission := __SCHEMA__.rystem_api_key_send_reserve($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11);
            IF admission<>1 THEN
                RETURN QUERY SELECT CASE WHEN admission=2 THEN 4 ELSE 0 END,NULL::uuid;
                RETURN;
            END IF;
            -- Any insert error aborts the same transaction, including quota mutations.
            new_id := gen_random_uuid();
            INSERT INTO __SCHEMA__.email_outbox(tenant_id,id,key_id,sender_id,domain_id,sender_address,domain_name,
                tenant_version,sender_version,domain_version,group_id,group_version,idempotency_key,fingerprint,
                fingerprint_version,recipients,subject,text_body,html_body,to_count,cc_count,reply_to)
                VALUES ($1,new_id,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$18,$14,$15,$16,$17,$19,$20,$21);
            RETURN QUERY SELECT 1,new_id;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_outbox_enqueue(
            uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[]) FROM PUBLIC;

        -- Recreate the claim function because PostgreSQL cannot change its table return type in place.
        DROP FUNCTION IF EXISTS __SCHEMA__.rystem_api_key_outbox_worker_claim();
        CREATE FUNCTION __SCHEMA__.rystem_api_key_outbox_worker_claim()
        RETURNS TABLE (tenant_id uuid,message_id uuid,lease_id uuid,lease_until timestamptz,attempt_count integer,
            key_id uuid,sender_id uuid,domain_id uuid,sender_address text,domain_name text,
            tenant_version bigint,sender_version bigint,domain_version bigint,group_id uuid,group_version bigint,
            idempotency_key text,fingerprint bytea,recipients text[],subject text,text_body text,html_body text,
            to_count integer,cc_count integer,reply_to text[])
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE target_tenant uuid; target_id uuid;
        BEGIN
            -- Bounded recovery: never retry a message whose external handoff may have started.
            WITH expired AS (
                SELECT e.tenant_id,e.id FROM __SCHEMA__.email_outbox e
                WHERE e.state IN ('leased','handing_off') AND e.lease_until<=clock_timestamp()
                ORDER BY e.lease_until,e.id LIMIT 100 FOR UPDATE SKIP LOCKED
            )
            UPDATE __SCHEMA__.email_outbox e SET
                state=CASE WHEN e.state='handing_off' THEN 'uncertain' WHEN e.attempt_count>=5 THEN 'failed' ELSE 'pending' END,
                failure_code=CASE WHEN e.state='handing_off' THEN 'handoff_unknown' WHEN e.attempt_count>=5 THEN 'retry_exhausted' ELSE NULL END,
                completed_at=CASE WHEN e.state='handing_off' OR e.attempt_count>=5 THEN clock_timestamp() ELSE NULL END,
                next_attempt_at=clock_timestamp()+make_interval(secs=>30*(1 << greatest(e.attempt_count-1,0))),
                lease_id=NULL,lease_until=NULL
            FROM expired x WHERE e.tenant_id=x.tenant_id AND e.id=x.id;

            SELECT e.tenant_id,e.id INTO target_tenant,target_id
                FROM __SCHEMA__.email_outbox e
                WHERE e.state='pending' AND e.attempt_count<5 AND e.next_attempt_at<=clock_timestamp()
                ORDER BY e.next_attempt_at,e.created_at,e.id LIMIT 1 FOR UPDATE SKIP LOCKED;
            IF NOT FOUND THEN RETURN; END IF;
            RETURN QUERY
                UPDATE __SCHEMA__.email_outbox e SET state='leased',attempt_count=e.attempt_count+1,
                    lease_id=gen_random_uuid(),lease_until=clock_timestamp()+interval '2 minutes'
                WHERE e.tenant_id=target_tenant AND e.id=target_id
                RETURNING e.tenant_id,e.id,e.lease_id,e.lease_until,e.attempt_count,
                    e.key_id,e.sender_id,e.domain_id,e.sender_address,e.domain_name,e.tenant_version,e.sender_version,
                    e.domain_version,e.group_id,e.group_version,e.idempotency_key,e.fingerprint,e.recipients,e.subject,
                    e.text_body,e.html_body,e.to_count,e.cc_count,e.reply_to;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_outbox_worker_claim() FROM PUBLIC;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_outbox_retention()
        RETURNS TABLE (purged integer,deleted integer)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE cutoff timestamptz:=clock_timestamp(); target_tenant uuid; item record;
            scrubbed integer:=0; removed integer:=0;
        BEGIN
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
                        SET recipients=NULL,reply_to=NULL,subject=NULL,text_body=NULL,html_body=NULL,feedback_token=NULL,payload_purged_at=cutoff
                        WHERE e.tenant_id=target_tenant AND e.id=item.id;
                    scrubbed:=scrubbed+1;
                END IF;
            END LOOP;
            RETURN QUERY SELECT scrubbed,removed;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_outbox_retention() FROM PUBLIC;
        """;
}
