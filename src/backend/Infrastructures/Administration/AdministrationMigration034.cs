namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration034
{
    internal const string Sql = """
        ALTER TABLE __SCHEMA__.email_bounce_holds
            ADD COLUMN revision uuid NOT NULL DEFAULT gen_random_uuid(),
            ADD COLUMN evidence_complete boolean NOT NULL DEFAULT false;
        ALTER TABLE __SCHEMA__.email_bounce_holds ALTER COLUMN evidence_complete SET DEFAULT true;

        CREATE TABLE __SCHEMA__.email_bounce_overflow (
            tenant_id uuid NOT NULL REFERENCES __SCHEMA__.email_bounce_holds(tenant_id),
            address text COLLATE "C" NOT NULL CHECK (octet_length(address) BETWEEN 3 AND 254 AND address=lower(address COLLATE "C")),
            source_message_id uuid NOT NULL,
            recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (tenant_id,address)
        );
        CREATE TABLE __SCHEMA__.email_bounce_hold_audit (
            tenant_id uuid NOT NULL REFERENCES __SCHEMA__.tenants(id),
            revision uuid NOT NULL,
            held_at timestamptz NOT NULL,
            released_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            released_by uuid NOT NULL,
            PRIMARY KEY (tenant_id,revision),
            FOREIGN KEY (tenant_id,released_by) REFERENCES __SCHEMA__.administrators(tenant_id,id)
        );
        REVOKE ALL ON __SCHEMA__.email_bounce_overflow,__SCHEMA__.email_bounce_hold_audit FROM PUBLIC;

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
                        IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_bounce_overflow v WHERE v.tenant_id=$1 AND v.address=folded COLLATE "C") THEN
                            IF (SELECT count(*) FROM __SCHEMA__.email_bounce_overflow v WHERE v.tenant_id=$1)>=10000 THEN
                                UPDATE __SCHEMA__.email_bounce_holds h SET evidence_complete=false WHERE h.tenant_id=$1;
                            ELSE
                                INSERT INTO __SCHEMA__.email_bounce_overflow(tenant_id,address,source_message_id)
                                    VALUES ($1,folded,$2);
                            END IF;
                        END IF;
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

        CREATE FUNCTION __SCHEMA__.rystem_api_key_bounce_hold_status(uuid,uuid,bigint)
        RETURNS TABLE (revision uuid,held_at timestamptz,evidence_complete boolean,remaining integer)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        BEGIN
            IF $1 IS NULL OR $1 IS DISTINCT FROM NULLIF(current_setting('rystem.tenant_id',true),'')::uuid
                OR $2 IS NULL OR $3 IS NULL OR $3<0 THEN RETURN; END IF;
            PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id=$1 AND t.active FOR UPDATE;
            IF NOT FOUND THEN RETURN; END IF;
            PERFORM 1 FROM __SCHEMA__.administrators a WHERE a.tenant_id=$1 AND a.id=$2
                AND a.version=$3 AND a.enabled AND NOT a.must_change_password FOR UPDATE;
            IF NOT FOUND THEN RETURN; END IF;
            RETURN QUERY SELECT h.revision,h.created_at,h.evidence_complete,
                (SELECT count(*)::integer FROM __SCHEMA__.email_bounce_overflow v WHERE v.tenant_id=$1)
                FROM __SCHEMA__.email_bounce_holds h WHERE h.tenant_id=$1;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_bounce_hold_status(uuid,uuid,bigint) FROM PUBLIC;

        -- 0 forbidden, 1 still held, 2 released, 3 conflict/invalid revision.
        CREATE FUNCTION __SCHEMA__.rystem_api_key_bounce_hold_reconcile(uuid,uuid,bigint,uuid)
        RETURNS TABLE (status integer,moved integer,remaining integer)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE hold __SCHEMA__.email_bounce_holds%ROWTYPE; evidence record;
            used integer; transferred integer:=0; outstanding integer;
        BEGIN
            IF $1 IS NULL OR $1 IS DISTINCT FROM NULLIF(current_setting('rystem.tenant_id',true),'')::uuid
                OR $2 IS NULL OR $3 IS NULL OR $3<0 THEN RETURN QUERY SELECT 0,0,0; RETURN; END IF;
            PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id=$1 AND t.active FOR UPDATE;
            IF NOT FOUND THEN RETURN QUERY SELECT 0,0,0; RETURN; END IF;
            PERFORM 1 FROM __SCHEMA__.administrators a WHERE a.tenant_id=$1 AND a.id=$2
                AND a.version=$3 AND a.enabled AND NOT a.must_change_password FOR UPDATE;
            IF NOT FOUND THEN RETURN QUERY SELECT 0,0,0; RETURN; END IF;
            SELECT * INTO hold FROM __SCHEMA__.email_bounce_holds h WHERE h.tenant_id=$1 AND h.revision=$4 FOR UPDATE;
            IF NOT FOUND THEN RETURN QUERY SELECT 3,0,0; RETURN; END IF;
            SELECT count(*)::integer INTO used FROM __SCHEMA__.email_recipient_suppressions s WHERE s.tenant_id=$1;
            FOR evidence IN SELECT v.address,v.source_message_id FROM __SCHEMA__.email_bounce_overflow v
                WHERE v.tenant_id=$1 ORDER BY v.address LIMIT 100 FOR UPDATE
            LOOP
                IF EXISTS (SELECT 1 FROM __SCHEMA__.email_recipient_suppressions s
                    WHERE s.tenant_id=$1 AND s.address=evidence.address COLLATE "C") THEN
                    UPDATE __SCHEMA__.email_recipient_suppressions s SET source_message_id=evidence.source_message_id,
                        release_allowed=false,revision=gen_random_uuid()
                        WHERE s.tenant_id=$1 AND s.address=evidence.address COLLATE "C" AND s.source_message_id IS NULL;
                ELSIF used<10000 THEN
                    INSERT INTO __SCHEMA__.email_recipient_suppressions(tenant_id,address,source_message_id,release_allowed)
                        VALUES ($1,evidence.address,evidence.source_message_id,false);
                    used:=used+1;
                ELSE CONTINUE;
                END IF;
                DELETE FROM __SCHEMA__.email_bounce_overflow v WHERE v.tenant_id=$1 AND v.address=evidence.address COLLATE "C";
                transferred:=transferred+1;
            END LOOP;
            SELECT count(*)::integer INTO outstanding FROM __SCHEMA__.email_bounce_overflow v WHERE v.tenant_id=$1;
            IF outstanding=0 AND hold.evidence_complete AND
                (SELECT count(*) FROM __SCHEMA__.email_bounce_hold_audit a WHERE a.tenant_id=$1)<10000 THEN
                INSERT INTO __SCHEMA__.email_bounce_hold_audit(tenant_id,revision,held_at,released_by)
                    VALUES ($1,hold.revision,hold.created_at,$2);
                DELETE FROM __SCHEMA__.email_bounce_holds h WHERE h.tenant_id=$1;
                RETURN QUERY SELECT 2,transferred,0;
            ELSE
                RETURN QUERY SELECT 1,transferred,outstanding;
            END IF;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_bounce_hold_reconcile(uuid,uuid,bigint,uuid) FROM PUBLIC;
        """;
}
