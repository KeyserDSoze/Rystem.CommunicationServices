namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration031
{
    internal const string Sql = """
        CREATE TABLE __SCHEMA__.email_recipient_bounces (
            tenant_id uuid NOT NULL,
            message_id uuid NOT NULL,
            recipient_index integer NOT NULL CHECK (recipient_index BETWEEN 1 AND 20),
            kind integer NOT NULL CHECK (kind IN (1,2)),
            recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (tenant_id,message_id,recipient_index),
            FOREIGN KEY (tenant_id,message_id) REFERENCES __SCHEMA__.email_outbox(tenant_id,id) ON DELETE CASCADE
        );
        CREATE TABLE __SCHEMA__.email_bounce_holds (
            tenant_id uuid PRIMARY KEY REFERENCES __SCHEMA__.tenants(id),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );
        REVOKE ALL ON __SCHEMA__.email_recipient_bounces,__SCHEMA__.email_bounce_holds FROM PUBLIC;

        ALTER TABLE __SCHEMA__.email_recipient_suppressions ALTER COLUMN actor_id DROP NOT NULL;
        ALTER TABLE __SCHEMA__.email_recipient_suppressions ADD COLUMN source_message_id uuid;
        ALTER TABLE __SCHEMA__.email_recipient_suppressions ADD CONSTRAINT suppression_provenance CHECK (
            (actor_id IS NOT NULL AND source_message_id IS NULL) OR
            (actor_id IS NULL AND source_message_id IS NOT NULL));

        -- Caller is a trusted feedback adapter, not an API key, public DSN or webhook.
        -- 0 denied, 1 recorded, 2 unchanged, 3 recorded with tenant hold.
        CREATE FUNCTION __SCHEMA__.rystem_api_key_bounce_record(uuid,uuid,text,integer)
        RETURNS integer LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE item __SCHEMA__.email_outbox%ROWTYPE; position integer; previous integer; folded text;
        BEGIN
            IF $1 IS NULL OR $2 IS NULL OR $3 IS NULL OR octet_length($3) NOT BETWEEN 3 AND 254
                OR $4 IS NULL OR $4 NOT IN (1,2) THEN RETURN 0; END IF;
            -- Feedback remains valid after key revocation or tenant suspension.
            PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id=$1 FOR UPDATE;
            IF NOT FOUND THEN RETURN 0; END IF;
            SELECT * INTO item FROM __SCHEMA__.email_outbox e WHERE e.tenant_id=$1 AND e.id=$2
                AND e.state IN ('sent','uncertain') FOR UPDATE;
            IF NOT FOUND THEN RETURN 0; END IF;
            SELECT v.ordinality::integer INTO position FROM unnest(item.recipients) WITH ORDINALITY AS v(address,ordinality)
                WHERE v.address COLLATE "C"=$3 COLLATE "C";
            IF NOT FOUND THEN RETURN 0; END IF;
            SELECT b.kind INTO previous FROM __SCHEMA__.email_recipient_bounces b
                WHERE b.tenant_id=$1 AND b.message_id=$2 AND b.recipient_index=position;
            IF FOUND AND previous >= $4 THEN RETURN 2; END IF;
            INSERT INTO __SCHEMA__.email_recipient_bounces(tenant_id,message_id,recipient_index,kind)
                VALUES ($1,$2,position,$4) ON CONFLICT (tenant_id,message_id,recipient_index)
                DO UPDATE SET kind=EXCLUDED.kind,recorded_at=clock_timestamp();
            IF $4=2 THEN
                folded:=lower($3 COLLATE "C");
                IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_recipient_suppressions s WHERE s.tenant_id=$1 AND s.address=folded COLLATE "C") THEN
                    IF (SELECT count(*) FROM __SCHEMA__.email_recipient_suppressions s WHERE s.tenant_id=$1)>=10000 THEN
                        INSERT INTO __SCHEMA__.email_bounce_holds(tenant_id) VALUES ($1) ON CONFLICT DO NOTHING;
                        RETURN 3;
                    END IF;
                    INSERT INTO __SCHEMA__.email_recipient_suppressions(tenant_id,address,source_message_id)
                        VALUES ($1,folded,$2);
                END IF;
            END IF;
            RETURN 1;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_bounce_record(uuid,uuid,text,integer) FROM PUBLIC;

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
                    AND prior.recipients=$14 COLLATE "C" AND prior.subject=$15 COLLATE "C" AND prior.text_body=$16 COLLATE "C"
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

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_outbox_worker_begin(uuid,uuid,uuid)
        RETURNS boolean
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE item __SCHEMA__.email_outbox%ROWTYPE;
        BEGIN
            -- Tenant-first lock order, consistent with authorization and enqueue.
            PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id=$1 FOR UPDATE;
            IF NOT FOUND THEN RETURN false; END IF;
            SELECT * INTO item FROM __SCHEMA__.email_outbox e
                WHERE e.tenant_id=$1 AND e.id=$2 AND e.lease_id=$3 AND e.state='leased'
                FOR UPDATE;
            IF NOT FOUND OR item.lease_until<=clock_timestamp() THEN RETURN false; END IF;
            IF NOT __SCHEMA__.rystem_api_key_send_current(item.tenant_id,item.key_id,item.sender_id,item.domain_id,
                item.sender_address,item.domain_name,item.tenant_version,item.sender_version,item.domain_version,item.group_id,item.group_version)
                THEN
                    UPDATE __SCHEMA__.email_outbox SET state='failed',failure_code='authorization_denied',
                        completed_at=clock_timestamp(),lease_id=NULL,lease_until=NULL WHERE tenant_id=$1 AND id=$2;
                    RETURN false;
            END IF;
            IF EXISTS (SELECT 1 FROM __SCHEMA__.email_bounce_holds h WHERE h.tenant_id=$1)
                OR EXISTS (SELECT 1 FROM __SCHEMA__.email_recipient_suppressions s
                WHERE s.tenant_id=$1 AND s.address=ANY(ARRAY(SELECT lower(v.address COLLATE "C") FROM unnest(item.recipients) AS v(address))))
                THEN
                    UPDATE __SCHEMA__.email_outbox SET state='failed',failure_code='recipient_suppressed',
                        completed_at=clock_timestamp(),lease_id=NULL,lease_until=NULL WHERE tenant_id=$1 AND id=$2;
                    RETURN false;
            END IF;
            IF item.lease_until<=clock_timestamp() THEN RETURN false; END IF;
            UPDATE __SCHEMA__.email_outbox SET state='handing_off',lease_until=clock_timestamp()+interval '2 minutes'
                WHERE tenant_id=$1 AND id=$2;
            RETURN true;
        END
        $function$;

        -- Return type evolves; offline operator must regrant the status capability.
        DROP FUNCTION __SCHEMA__.rystem_api_key_outbox_status(uuid,uuid,uuid);
        CREATE FUNCTION __SCHEMA__.rystem_api_key_outbox_status(uuid,uuid,uuid)
        RETURNS TABLE (message_id uuid,state text,attempt_count integer,created_at timestamptz,
            completed_at timestamptz,failure_code text,temporary_bounces integer,hard_bounces integer)
        LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
            SELECT e.id,e.state,e.attempt_count,e.created_at,e.completed_at,e.failure_code,
                (SELECT count(*)::integer FROM __SCHEMA__.email_recipient_bounces b WHERE b.tenant_id=e.tenant_id AND b.message_id=e.id AND b.kind=1),
                (SELECT count(*)::integer FROM __SCHEMA__.email_recipient_bounces b WHERE b.tenant_id=e.tenant_id AND b.message_id=e.id AND b.kind=2)
            FROM __SCHEMA__.email_outbox e
            JOIN __SCHEMA__.email_api_keys k ON k.tenant_id=e.tenant_id AND k.id=e.key_id
            JOIN __SCHEMA__.tenants t ON t.id=e.tenant_id
            WHERE e.tenant_id=$1 AND e.key_id=$2 AND e.id=$3 AND t.active
                AND k.revoked_at IS NULL AND k.expires_at>clock_timestamp();
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_outbox_status(uuid,uuid,uuid) FROM PUBLIC;
        """;
}
