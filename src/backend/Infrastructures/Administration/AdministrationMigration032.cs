namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration032
{
    internal const string Sql = """
        ALTER TABLE __SCHEMA__.email_outbox
            ALTER COLUMN recipients DROP NOT NULL,
            ALTER COLUMN subject DROP NOT NULL,
            ALTER COLUMN text_body DROP NOT NULL,
            ADD COLUMN payload_purged_at timestamptz,
            ADD CONSTRAINT outbox_payload_retention CHECK (
                (payload_purged_at IS NULL AND recipients IS NOT NULL AND subject IS NOT NULL AND text_body IS NOT NULL)
                OR (payload_purged_at IS NOT NULL AND state IN ('sent','failed','uncertain')
                    AND recipients IS NULL AND subject IS NULL AND text_body IS NULL));
        CREATE INDEX email_outbox_retention ON __SCHEMA__.email_outbox(tenant_id,completed_at,id)
            WHERE state IN ('sent','failed','uncertain');
        CREATE INDEX email_outbox_payload_retention ON __SCHEMA__.email_outbox(completed_at,tenant_id,id)
            WHERE state IN ('sent','failed','uncertain') AND payload_purged_at IS NULL;
        CREATE INDEX email_outbox_terminal_retention ON __SCHEMA__.email_outbox(completed_at,tenant_id,id)
            WHERE state IN ('sent','failed','uncertain');

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_outbox_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text)
        RETURNS TABLE (status integer,message_id uuid)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE prior __SCHEMA__.email_outbox%ROWTYPE; admission integer; new_id uuid;
        BEGIN
            -- Application additionally validates full canonical mailbox, Unicode and fingerprint semantics.
            IF $12 IS NULL OR length($12)>128 OR $12 COLLATE "C" !~ '^[A-Za-z0-9._-]{1,128}$'
                OR $13 IS NULL OR octet_length($13)<>32 OR $14 IS NULL
                OR cardinality($14) NOT BETWEEN 1 AND 20 OR array_ndims($14) IS DISTINCT FROM 1
                OR $15 IS NULL OR octet_length($15) NOT BETWEEN 1 AND 200
                OR $16 IS NULL OR octet_length($16) NOT BETWEEN 1 AND 32768
                OR $15 ~ '[[:cntrl:]]' OR strpos($16,chr(13))>0
                THEN RETURN QUERY SELECT 0,NULL::uuid; RETURN; END IF;
            IF EXISTS (SELECT 1 FROM unnest($14) AS v(address)
                    WHERE address IS NULL OR octet_length(address) NOT BETWEEN 3 AND 254 OR address ~ '[[:space:][:cntrl:]]')
                OR (SELECT count(DISTINCT address COLLATE "C") FROM unnest($14) AS v(address))<>cardinality($14)
                THEN RETURN QUERY SELECT 0,NULL::uuid; RETURN; END IF;

            PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id=$1 AND t.active FOR UPDATE;
            IF NOT FOUND OR NOT __SCHEMA__.rystem_api_key_send_current($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)
                THEN RETURN QUERY SELECT 0,NULL::uuid; RETURN; END IF;
            SELECT * INTO prior FROM __SCHEMA__.email_outbox e
                WHERE e.tenant_id=$1 AND e.key_id=$2 AND e.idempotency_key=$12 COLLATE "C";
            IF FOUND THEN
                IF prior.fingerprint=$13 AND prior.sender_id=$3 AND prior.domain_id=$4
                    AND prior.sender_address=$5 COLLATE "C" AND prior.domain_name=$6 COLLATE "C"
                    AND (prior.payload_purged_at IS NOT NULL OR
                        (prior.recipients=$14 COLLATE "C" AND prior.subject=$15 COLLATE "C" AND prior.text_body=$16 COLLATE "C"))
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
                tenant_version,sender_version,domain_version,group_id,group_version,idempotency_key,fingerprint,recipients,subject,text_body)
                VALUES ($1,new_id,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15,$16);
            RETURN QUERY SELECT 1,new_id;
        END
        $function$;

        -- Fixed, owner-defined retention, no caller-selected cutoff or message.
        CREATE FUNCTION __SCHEMA__.rystem_api_key_outbox_retention()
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
                    UPDATE __SCHEMA__.email_outbox e SET recipients=NULL,subject=NULL,text_body=NULL,payload_purged_at=cutoff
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
