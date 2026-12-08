namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration035
{
    internal const string Sql = """
        -- Remove the unfenced capability, not merely add a second overload.
        DROP FUNCTION __SCHEMA__.rystem_api_key_outbox_worker_begin(uuid,uuid,uuid);
        CREATE FUNCTION __SCHEMA__.rystem_api_key_outbox_worker_begin(uuid,uuid,uuid,uuid,bigint,bigint)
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
            -- Check exact signing identity and publication revision under the same tenant lock.
            -- A stale signing snapshot alone is retryable before handoff; do not mark handing_off.
            IF $4 IS NULL OR $5 IS NULL OR $6 IS NULL OR $5<>item.domain_version
                OR NOT __SCHEMA__.rystem_dkim_signing_current(item.tenant_id,item.domain_id,$4,$5,$6)
                THEN RETURN false; END IF;
            IF item.lease_until<=clock_timestamp() THEN RETURN false; END IF;
            UPDATE __SCHEMA__.email_outbox SET state='handing_off',lease_until=clock_timestamp()+interval '2 minutes'
                WHERE tenant_id=$1 AND id=$2;
            RETURN true;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_outbox_worker_begin(uuid,uuid,uuid,uuid,bigint,bigint) FROM PUBLIC;
        """;
}
