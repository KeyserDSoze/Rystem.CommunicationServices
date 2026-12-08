namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration029
{
    internal const string Sql = """
        CREATE TABLE __SCHEMA__.email_recipient_suppressions (
            tenant_id uuid NOT NULL REFERENCES __SCHEMA__.tenants(id),
            address text COLLATE "C" NOT NULL CHECK (octet_length(address) BETWEEN 3 AND 254 AND address=lower(address COLLATE "C")),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            actor_id uuid NOT NULL,
            PRIMARY KEY (tenant_id,address),
            FOREIGN KEY (tenant_id,actor_id) REFERENCES __SCHEMA__.administrators(tenant_id,id)
        );
        -- Immutable suppression row records who added it and when. No deletion/release capability yet.
        REVOKE ALL ON __SCHEMA__.email_recipient_suppressions FROM PUBLIC;
        CREATE FUNCTION __SCHEMA__.rystem_api_key_suppression_add(uuid,uuid,bigint,text)
        RETURNS integer LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        BEGIN
            IF $1 IS NULL OR $1 IS DISTINCT FROM NULLIF(current_setting('rystem.tenant_id',true),'')::uuid
                OR $2 IS NULL OR $3 IS NULL OR $3<0 OR $4 IS NULL OR octet_length($4) NOT BETWEEN 3 AND 254
                OR $4 COLLATE "C"<>lower($4 COLLATE "C") OR $4 COLLATE "C" !~ '^[!-~]+@[!-~]+$'
                OR length($4)-length(replace($4,'@',''))<>1
                THEN RETURN 3; END IF;
            PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id=$1 AND t.active FOR UPDATE;
            IF NOT FOUND THEN RETURN 0; END IF;
            PERFORM 1 FROM __SCHEMA__.administrators a WHERE a.tenant_id=$1 AND a.id=$2
                AND a.version=$3 AND a.enabled AND NOT a.must_change_password FOR UPDATE;
            IF NOT FOUND THEN RETURN 0; END IF;
            IF EXISTS (SELECT 1 FROM __SCHEMA__.email_recipient_suppressions s WHERE s.tenant_id=$1 AND s.address=$4 COLLATE "C")
                THEN RETURN 1; END IF;
            IF (SELECT count(*) FROM __SCHEMA__.email_recipient_suppressions s WHERE s.tenant_id=$1)>=10000
                THEN RETURN 2; END IF;
            INSERT INTO __SCHEMA__.email_recipient_suppressions(tenant_id,address,actor_id) VALUES ($1,$4,$2);
            RETURN 1;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_suppression_add(uuid,uuid,bigint,text) FROM PUBLIC;

        CREATE FUNCTION __SCHEMA__.rystem_api_key_suppression_list(uuid,uuid,bigint,text,integer)
        RETURNS TABLE (address text,created_at timestamptz,actor_id uuid)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        BEGIN
            IF $1 IS NULL OR $1 IS DISTINCT FROM NULLIF(current_setting('rystem.tenant_id',true),'')::uuid
                OR $2 IS NULL OR $3 IS NULL OR $3<0 OR $5 IS NULL OR $5 NOT BETWEEN 1 AND 100
                THEN RETURN; END IF;
            PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id=$1 AND t.active FOR UPDATE;
            IF NOT FOUND THEN RETURN; END IF;
            PERFORM 1 FROM __SCHEMA__.administrators a WHERE a.tenant_id=$1 AND a.id=$2
                AND a.version=$3 AND a.enabled AND NOT a.must_change_password FOR UPDATE;
            IF NOT FOUND THEN RETURN; END IF;
            RETURN QUERY SELECT s.address,s.created_at,s.actor_id FROM __SCHEMA__.email_recipient_suppressions s
                WHERE s.tenant_id=$1 AND ($4 IS NULL OR s.address>$4 COLLATE "C")
                ORDER BY s.address LIMIT $5;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_suppression_list(uuid,uuid,bigint,text,integer) FROM PUBLIC;

        ALTER TABLE __SCHEMA__.email_outbox DROP CONSTRAINT email_outbox_failure_code_check;
        ALTER TABLE __SCHEMA__.email_outbox DROP CONSTRAINT outbox_failure;
        ALTER TABLE __SCHEMA__.email_outbox ADD CONSTRAINT email_outbox_failure_code_check
            CHECK (failure_code IN ('retry_exhausted','handoff_unknown','authorization_denied','permanent_failure','recipient_suppressed'));
        ALTER TABLE __SCHEMA__.email_outbox ADD CONSTRAINT outbox_failure CHECK (
            (state='failed' AND failure_code IN ('retry_exhausted','authorization_denied','permanent_failure','recipient_suppressed') AND failure_code IS NOT NULL)
            OR (state='uncertain' AND failure_code='handoff_unknown' AND failure_code IS NOT NULL)
            OR (state NOT IN ('failed','uncertain') AND failure_code IS NULL));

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
            IF EXISTS (SELECT 1 FROM __SCHEMA__.email_recipient_suppressions s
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
        """;
}
