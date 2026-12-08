namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration033
{
    internal const string Sql = """
        ALTER TABLE __SCHEMA__.email_recipient_suppressions
            ADD COLUMN revision uuid NOT NULL DEFAULT gen_random_uuid(),
            ADD COLUMN release_allowed boolean NOT NULL DEFAULT false;
        -- Historical manual entries may already have hard bounce evidence that was purged.
        -- Do not enable release for any pre-migration record.
        ALTER TABLE __SCHEMA__.email_recipient_suppressions ALTER COLUMN release_allowed SET DEFAULT true;
        ALTER TABLE __SCHEMA__.email_recipient_suppressions DROP CONSTRAINT suppression_provenance;
        ALTER TABLE __SCHEMA__.email_recipient_suppressions ADD CONSTRAINT suppression_provenance
            CHECK (actor_id IS NOT NULL OR source_message_id IS NOT NULL);

        CREATE TABLE __SCHEMA__.email_suppression_release_audit (
            tenant_id uuid NOT NULL REFERENCES __SCHEMA__.tenants(id),
            revision uuid NOT NULL,
            address text COLLATE "C" NOT NULL CHECK (octet_length(address) BETWEEN 3 AND 254),
            original_actor_id uuid NOT NULL,
            original_created_at timestamptz NOT NULL,
            released_by uuid NOT NULL,
            reason text NOT NULL CHECK (reason IN ('confirmed_error','confirmed_reconsent')),
            released_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (tenant_id,revision),
            FOREIGN KEY (tenant_id,original_actor_id) REFERENCES __SCHEMA__.administrators(tenant_id,id),
            FOREIGN KEY (tenant_id,released_by) REFERENCES __SCHEMA__.administrators(tenant_id,id)
        );
        REVOKE ALL ON __SCHEMA__.email_suppression_release_audit FROM PUBLIC;

        CREATE FUNCTION __SCHEMA__.rystem_api_key_suppression_release(uuid,uuid,bigint,text,uuid,text)
        RETURNS integer LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE item __SCHEMA__.email_recipient_suppressions%ROWTYPE;
        BEGIN
            IF $1 IS NULL OR $1 IS DISTINCT FROM NULLIF(current_setting('rystem.tenant_id',true),'')::uuid
                OR $2 IS NULL OR $3 IS NULL OR $3<0 OR $4 IS NULL OR octet_length($4) NOT BETWEEN 3 AND 254
                OR $4 COLLATE "C"<>lower($4 COLLATE "C") OR $5 IS NULL
                OR $5='00000000-0000-0000-0000-000000000000'::uuid
                OR $6 IS NULL OR $6 NOT IN ('confirmed_error','confirmed_reconsent')
                THEN RETURN 3; END IF;
            PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id=$1 AND t.active FOR UPDATE;
            IF NOT FOUND THEN RETURN 0; END IF;
            PERFORM 1 FROM __SCHEMA__.administrators a WHERE a.tenant_id=$1 AND a.id=$2
                AND a.version=$3 AND a.enabled AND NOT a.must_change_password FOR UPDATE;
            IF NOT FOUND THEN RETURN 0; END IF;
            SELECT * INTO item FROM __SCHEMA__.email_recipient_suppressions s
                WHERE s.tenant_id=$1 AND s.address=$4 COLLATE "C" FOR UPDATE;
            IF NOT FOUND OR item.revision<>$5 OR NOT item.release_allowed OR item.source_message_id IS NOT NULL
                OR item.actor_id IS NULL THEN RETURN 2; END IF;
            IF (SELECT count(*) FROM __SCHEMA__.email_suppression_release_audit a WHERE a.tenant_id=$1)>=10000
                THEN RETURN 2; END IF;
            INSERT INTO __SCHEMA__.email_suppression_release_audit(tenant_id,revision,address,original_actor_id,
                original_created_at,released_by,reason)
                VALUES ($1,item.revision,item.address,item.actor_id,item.created_at,$2,$6);
            DELETE FROM __SCHEMA__.email_recipient_suppressions s
                WHERE s.tenant_id=$1 AND s.address=$4 COLLATE "C" AND s.revision=$5;
            RETURN 1;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_suppression_release(uuid,uuid,bigint,text,uuid,text) FROM PUBLIC;

        -- The result shape evolves. Regrant the list function offline.
        DROP FUNCTION __SCHEMA__.rystem_api_key_suppression_list(uuid,uuid,bigint,text,integer);
        CREATE FUNCTION __SCHEMA__.rystem_api_key_suppression_list(uuid,uuid,bigint,text,integer)
        RETURNS TABLE (address text,created_at timestamptz,actor_id uuid,revision uuid,is_hard_bounce boolean,can_release boolean)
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
            RETURN QUERY SELECT s.address,s.created_at,s.actor_id,s.revision,s.source_message_id IS NOT NULL,
                s.release_allowed AND s.source_message_id IS NULL FROM __SCHEMA__.email_recipient_suppressions s
                WHERE s.tenant_id=$1 AND ($4 IS NULL OR s.address>$4 COLLATE "C")
                ORDER BY s.address LIMIT $5;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_suppression_list(uuid,uuid,bigint,text,integer) FROM PUBLIC;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_bounce_record(uuid,uuid,text,integer)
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
                ELSE
                    -- Preserve original manual actor/time, but hard evidence permanently prevents release.
                    UPDATE __SCHEMA__.email_recipient_suppressions s SET source_message_id=$2,
                        release_allowed=false,revision=gen_random_uuid()
                        WHERE s.tenant_id=$1 AND s.address=folded COLLATE "C" AND s.source_message_id IS NULL;
                END IF;
            END IF;
            RETURN 1;
        END
        $function$;
        """;
}
