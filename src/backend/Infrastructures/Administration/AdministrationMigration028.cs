namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration028
{
    internal const string Sql = """
        ALTER TABLE __SCHEMA__.email_outbox DROP CONSTRAINT email_outbox_state_check;
        ALTER TABLE __SCHEMA__.email_outbox
            ADD COLUMN attempt_count integer NOT NULL DEFAULT 0 CHECK (attempt_count BETWEEN 0 AND 5),
            ADD COLUMN next_attempt_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            ADD COLUMN lease_id uuid,
            ADD COLUMN lease_until timestamptz,
            ADD COLUMN completed_at timestamptz,
            ADD COLUMN failure_code text CHECK (failure_code IN ('retry_exhausted','handoff_unknown','authorization_denied','permanent_failure')),
            ADD CONSTRAINT outbox_state CHECK (state IN ('pending','leased','handing_off','sent','failed','uncertain')),
            ADD CONSTRAINT outbox_lease CHECK (
                (state IN ('leased','handing_off') AND lease_id IS NOT NULL AND lease_until IS NOT NULL AND attempt_count>0)
                OR (state NOT IN ('leased','handing_off') AND lease_id IS NULL AND lease_until IS NULL)),
            ADD CONSTRAINT outbox_terminal CHECK (
                (state IN ('sent','failed','uncertain') AND completed_at IS NOT NULL)
                OR (state NOT IN ('sent','failed','uncertain') AND completed_at IS NULL)),
            ADD CONSTRAINT outbox_failure CHECK (
                (state='failed' AND failure_code IN ('retry_exhausted','authorization_denied','permanent_failure') AND failure_code IS NOT NULL)
                OR (state='uncertain' AND failure_code='handoff_unknown' AND failure_code IS NOT NULL)
                OR (state NOT IN ('failed','uncertain') AND failure_code IS NULL));
        DROP INDEX __SCHEMA__.email_outbox_pending;
        CREATE INDEX email_outbox_due ON __SCHEMA__.email_outbox(next_attempt_at,created_at,id) WHERE state='pending';
        CREATE INDEX email_outbox_expired ON __SCHEMA__.email_outbox(lease_until,id) WHERE state IN ('leased','handing_off');

        CREATE FUNCTION __SCHEMA__.rystem_api_key_outbox_worker_claim()
        RETURNS TABLE (tenant_id uuid,message_id uuid,lease_id uuid,lease_until timestamptz,attempt_count integer,
            key_id uuid,sender_id uuid,domain_id uuid,sender_address text,domain_name text,
            tenant_version bigint,sender_version bigint,domain_version bigint,group_id uuid,group_version bigint,
            idempotency_key text,fingerprint bytea,recipients text[],subject text,text_body text)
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
                    e.domain_version,e.group_id,e.group_version,e.idempotency_key,e.fingerprint,e.recipients,e.subject,e.text_body;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_outbox_worker_claim() FROM PUBLIC;

        CREATE FUNCTION __SCHEMA__.rystem_api_key_outbox_worker_begin(uuid,uuid,uuid)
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
            IF item.lease_until<=clock_timestamp() THEN RETURN false; END IF;
            UPDATE __SCHEMA__.email_outbox SET state='handing_off',lease_until=clock_timestamp()+interval '2 minutes'
                WHERE tenant_id=$1 AND id=$2;
            RETURN true;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_outbox_worker_begin(uuid,uuid,uuid) FROM PUBLIC;

        -- 1 retry before handoff; 2 permanent failure before handoff; 3 accepted; 4 uncertain.
        CREATE FUNCTION __SCHEMA__.rystem_api_key_outbox_worker_complete(uuid,uuid,uuid,integer)
        RETURNS boolean
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE item __SCHEMA__.email_outbox%ROWTYPE; next_state text; reason text;
        BEGIN
            IF $4 IS NULL OR $4 NOT BETWEEN 1 AND 4 THEN RETURN false; END IF;
            SELECT * INTO item FROM __SCHEMA__.email_outbox e WHERE e.tenant_id=$1 AND e.id=$2
                AND e.lease_id=$3 AND e.state IN ('leased','handing_off') FOR UPDATE;
            IF NOT FOUND OR item.lease_until<=clock_timestamp() THEN RETURN false; END IF;
            IF item.state='leased' AND $4 IN (1,2) THEN
                next_state:=CASE WHEN $4=1 AND item.attempt_count<5 THEN 'pending' ELSE 'failed' END;
                reason:=CASE WHEN $4=2 THEN 'permanent_failure' WHEN next_state='failed' THEN 'retry_exhausted' ELSE NULL END;
            ELSIF item.state='handing_off' AND $4 IN (3,4) THEN
                next_state:=CASE WHEN $4=3 THEN 'sent' ELSE 'uncertain' END;
                reason:=CASE WHEN $4=4 THEN 'handoff_unknown' ELSE NULL END;
            ELSE RETURN false;
            END IF;
            UPDATE __SCHEMA__.email_outbox SET state=next_state,failure_code=reason,
                completed_at=CASE WHEN next_state='pending' THEN NULL ELSE clock_timestamp() END,
                next_attempt_at=clock_timestamp()+make_interval(secs=>30*(1 << greatest(item.attempt_count-1,0))),
                lease_id=NULL,lease_until=NULL WHERE tenant_id=$1 AND id=$2;
            RETURN true;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_outbox_worker_complete(uuid,uuid,uuid,integer) FROM PUBLIC;
        """;
}
