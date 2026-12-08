namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration027
{
    internal const string Sql = """
        CREATE TABLE __SCHEMA__.email_outbox (
            tenant_id uuid NOT NULL,
            id uuid NOT NULL,
            key_id uuid NOT NULL,
            sender_id uuid NOT NULL,
            domain_id uuid NOT NULL,
            sender_address text COLLATE "C" NOT NULL CHECK (octet_length(sender_address) BETWEEN 3 AND 254),
            domain_name text COLLATE "C" NOT NULL CHECK (octet_length(domain_name) BETWEEN 3 AND 232),
            tenant_version bigint NOT NULL CHECK (tenant_version>=0),
            sender_version bigint NOT NULL CHECK (sender_version>=0),
            domain_version bigint NOT NULL CHECK (domain_version>=0),
            group_id uuid,
            group_version bigint,
            CHECK ((group_id IS NULL AND group_version IS NULL) OR
                (group_id IS NOT NULL AND group_version IS NOT NULL AND group_version>=0)),
            idempotency_key text COLLATE "C" NOT NULL CHECK (idempotency_key ~ '^[A-Za-z0-9._-]{1,128}$'),
            fingerprint bytea NOT NULL CHECK (octet_length(fingerprint)=32),
            fingerprint_version integer NOT NULL DEFAULT 1 CHECK (fingerprint_version=1),
            recipients text[] COLLATE "C" NOT NULL CHECK (array_ndims(recipients)=1 AND cardinality(recipients) BETWEEN 1 AND 20),
            subject text COLLATE "C" NOT NULL CHECK (octet_length(subject) BETWEEN 1 AND 200),
            text_body text COLLATE "C" NOT NULL CHECK (octet_length(text_body) BETWEEN 1 AND 32768),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            state text NOT NULL DEFAULT 'pending' CHECK (state='pending'),
            PRIMARY KEY (tenant_id,id),
            UNIQUE (id),
            UNIQUE (tenant_id,key_id,idempotency_key),
            FOREIGN KEY (tenant_id,key_id) REFERENCES __SCHEMA__.email_api_keys(tenant_id,id),
            FOREIGN KEY (tenant_id,sender_id) REFERENCES __SCHEMA__.email_senders(tenant_id,id),
            FOREIGN KEY (tenant_id,domain_id) REFERENCES __SCHEMA__.email_domains(tenant_id,id),
            FOREIGN KEY (tenant_id,group_id) REFERENCES __SCHEMA__.email_sender_groups(tenant_id,id)
        );
        CREATE INDEX email_outbox_pending ON __SCHEMA__.email_outbox(created_at,id) WHERE state='pending';
        REVOKE ALL ON __SCHEMA__.email_outbox FROM PUBLIC;

        CREATE FUNCTION __SCHEMA__.rystem_api_key_outbox_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text)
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
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_outbox_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text) FROM PUBLIC;
        """;
}
