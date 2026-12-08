namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration036
{
    internal const string Sql = """
        ALTER TABLE __SCHEMA__.email_outbox ADD COLUMN feedback_token uuid;
        ALTER TABLE __SCHEMA__.email_outbox ADD CONSTRAINT email_outbox_feedback_scope CHECK (
            feedback_token IS NULL OR (state IN ('handing_off','sent','uncertain') AND payload_purged_at IS NULL
                AND feedback_token<>id AND feedback_token IS DISTINCT FROM lease_id));
        CREATE UNIQUE INDEX email_outbox_feedback_token ON __SCHEMA__.email_outbox(feedback_token)
            WHERE feedback_token IS NOT NULL;
        -- No legacy backfill; only a newly confirmed handoff creates a correlation.
        DROP FUNCTION __SCHEMA__.rystem_api_key_outbox_worker_begin(uuid,uuid,uuid,uuid,bigint,bigint);
        CREATE FUNCTION __SCHEMA__.rystem_api_key_outbox_worker_begin(uuid,uuid,uuid,uuid,bigint,bigint)
        RETURNS uuid
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE item __SCHEMA__.email_outbox%ROWTYPE; token uuid;
        BEGIN
            -- Tenant-first lock order, consistent with authorization and enqueue.
            PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id=$1 FOR UPDATE;
            IF NOT FOUND THEN RETURN NULL; END IF;
            SELECT * INTO item FROM __SCHEMA__.email_outbox e
                WHERE e.tenant_id=$1 AND e.id=$2 AND e.lease_id=$3 AND e.state='leased'
                FOR UPDATE;
            IF NOT FOUND OR item.lease_until<=clock_timestamp() THEN RETURN NULL; END IF;
            IF NOT __SCHEMA__.rystem_api_key_send_current(item.tenant_id,item.key_id,item.sender_id,item.domain_id,
                item.sender_address,item.domain_name,item.tenant_version,item.sender_version,item.domain_version,item.group_id,item.group_version)
                THEN
                    UPDATE __SCHEMA__.email_outbox SET state='failed',failure_code='authorization_denied',
                        completed_at=clock_timestamp(),lease_id=NULL,lease_until=NULL WHERE tenant_id=$1 AND id=$2;
                    RETURN NULL;
            END IF;
            IF EXISTS (SELECT 1 FROM __SCHEMA__.email_bounce_holds h WHERE h.tenant_id=$1)
                OR EXISTS (SELECT 1 FROM __SCHEMA__.email_recipient_suppressions s
                WHERE s.tenant_id=$1 AND s.address=ANY(ARRAY(SELECT lower(v.address COLLATE "C") FROM unnest(item.recipients) AS v(address))))
                THEN
                    UPDATE __SCHEMA__.email_outbox SET state='failed',failure_code='recipient_suppressed',
                        completed_at=clock_timestamp(),lease_id=NULL,lease_until=NULL WHERE tenant_id=$1 AND id=$2;
                    RETURN NULL;
            END IF;
            -- Check exact signing identity and publication revision under the same tenant lock.
            -- A stale signing snapshot alone is retryable before handoff; do not mark handing_off.
            IF $4 IS NULL OR $5 IS NULL OR $6 IS NULL OR $5<>item.domain_version
                OR NOT __SCHEMA__.rystem_dkim_signing_current(item.tenant_id,item.domain_id,$4,$5,$6)
                THEN RETURN NULL; END IF;
            IF item.lease_until<=clock_timestamp() THEN RETURN NULL; END IF;
            token:=gen_random_uuid();
            UPDATE __SCHEMA__.email_outbox SET state='handing_off',lease_until=clock_timestamp()+interval '2 minutes',feedback_token=token
                WHERE tenant_id=$1 AND id=$2;
            RETURN token;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_outbox_worker_begin(uuid,uuid,uuid,uuid,bigint,bigint) FROM PUBLIC;

        CREATE FUNCTION __SCHEMA__.rystem_api_key_feedback_resolve(uuid)
        RETURNS TABLE(tenant_id uuid,message_id uuid,recipients text[])
        LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
            SELECT e.tenant_id,e.id,e.recipients FROM __SCHEMA__.email_outbox e
            WHERE e.feedback_token=$1 AND e.state IN ('sent','uncertain')
                AND e.payload_purged_at IS NULL AND e.recipients IS NOT NULL
                AND e.completed_at>clock_timestamp()-interval '720 hours';
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_feedback_resolve(uuid) FROM PUBLIC;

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
                    UPDATE __SCHEMA__.email_outbox e SET recipients=NULL,subject=NULL,text_body=NULL,feedback_token=NULL,payload_purged_at=cutoff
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
