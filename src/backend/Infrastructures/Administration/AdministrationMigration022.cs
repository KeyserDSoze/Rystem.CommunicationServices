namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration022
{
    internal const string Sql = """
        ALTER TABLE __SCHEMA__.email_api_keys ADD COLUMN revoked_at timestamptz;
        ALTER TABLE __SCHEMA__.email_api_keys ADD COLUMN replaced_by uuid;
        ALTER TABLE __SCHEMA__.email_api_keys ADD CONSTRAINT api_key_revocation_state
            CHECK ((revoked_at IS NULL OR revoked_at >= created_at)
                AND (replaced_by IS NULL OR (revoked_at IS NOT NULL AND replaced_by <> id)));
        ALTER TABLE __SCHEMA__.email_api_keys ADD FOREIGN KEY (tenant_id,replaced_by)
            REFERENCES __SCHEMA__.email_api_keys(tenant_id,id);
        CREATE UNIQUE INDEX email_api_key_replacement ON __SCHEMA__.email_api_keys(tenant_id,replaced_by)
            WHERE replaced_by IS NOT NULL;
        ALTER TABLE __SCHEMA__.email_api_key_audit DROP CONSTRAINT email_api_key_audit_action_check;
        ALTER TABLE __SCHEMA__.email_api_key_audit ADD CONSTRAINT email_api_key_audit_action_check
            CHECK (action IN ('api_key.issued','api_key.revoked','api_key.rotated'));

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_issue(uuid,uuid,bigint,uuid,text,bytea,integer,uuid[],uuid[])
        RETURNS timestamptz LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
        AS $function$
        DECLARE
            instant timestamptz;
            expiration timestamptz;
        BEGIN
            IF $1 IS NULL OR $1 IS DISTINCT FROM NULLIF(current_setting('rystem.tenant_id', true),'')::uuid
                OR $2 IS NULL OR $3 IS NULL OR $3 < 0 OR $4 IS NULL OR $4='00000000-0000-0000-0000-000000000000'
                OR $5 IS NULL OR length($5)>80 OR $5 COLLATE "C" !~ '^[A-Za-z0-9]([A-Za-z0-9 ._-]{0,78}[A-Za-z0-9])?$'
                OR $6 IS NULL OR octet_length($6)<>32 OR $7 IS NULL OR $7 NOT BETWEEN 1 AND 365
                OR $8 IS NULL OR $9 IS NULL OR coalesce(array_ndims($8),1)<>1 OR coalesce(array_ndims($9),1)<>1
                OR cardinality($8)+cardinality($9) NOT BETWEEN 1 AND 100
                THEN RETURN NULL; END IF;
            IF array_position($8,NULL) IS NOT NULL OR array_position($9,NULL) IS NOT NULL
                OR (SELECT count(DISTINCT value) FROM unnest($8) AS v(value))<>cardinality($8)
                OR (SELECT count(DISTINCT value) FROM unnest($9) AS v(value))<>cardinality($9)
                THEN RETURN NULL; END IF;

            PERFORM 1 FROM __SCHEMA__.tenants WHERE id=$1 AND active FOR UPDATE;
            IF NOT FOUND THEN RETURN NULL; END IF;
            PERFORM 1 FROM __SCHEMA__.administrators WHERE tenant_id=$1 AND id=$2 AND version=$3
                AND enabled AND NOT must_change_password FOR UPDATE;
            IF NOT FOUND THEN RETURN NULL; END IF;
            IF (SELECT count(*) FROM __SCHEMA__.email_api_keys WHERE tenant_id=$1)>=1000
                OR (SELECT count(*) FROM __SCHEMA__.email_api_keys WHERE tenant_id=$1 AND revoked_at IS NULL AND expires_at>clock_timestamp())>=100
                THEN RETURN NULL; END IF;
            instant := clock_timestamp();
            IF (SELECT count(*) FROM __SCHEMA__.email_senders s JOIN __SCHEMA__.email_domains d
                    ON d.tenant_id=s.tenant_id AND d.id=s.domain_id
                WHERE s.tenant_id=$1 AND s.id=ANY($8) AND s.enabled AND d.claimed AND d.enabled
                    AND NOT d.retired AND d.verified_until>instant)<>cardinality($8)
                OR (SELECT count(*) FROM __SCHEMA__.email_sender_groups g
                    WHERE g.tenant_id=$1 AND g.id=ANY($9) AND g.enabled)<>cardinality($9)
                THEN RETURN NULL; END IF;
            -- Use a duration of exact UTC days, independent of session timezone / DST.
            expiration := instant + ($7 * interval '24 hours');
            INSERT INTO __SCHEMA__.email_api_keys(tenant_id,id,name,digest,created_at,expires_at)
                VALUES ($1,$4,$5,$6,instant,expiration) ON CONFLICT DO NOTHING;
            IF NOT FOUND THEN RETURN NULL; END IF;
            INSERT INTO __SCHEMA__.email_api_key_grants(tenant_id,key_id,target_kind,target_id)
                SELECT $1,$4,1::smallint,value FROM unnest($8) AS v(value)
                UNION ALL SELECT $1,$4,2::smallint,value FROM unnest($9) AS v(value);
            INSERT INTO __SCHEMA__.email_api_key_audit(id,tenant_id,key_id,actor_administrator_id,action)
                VALUES (gen_random_uuid(),$1,$4,$2,'api_key.issued');
            RETURN expiration;
        END
        $function$;

        CREATE FUNCTION __SCHEMA__.rystem_api_key_revoke(uuid,uuid,bigint,uuid)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
        AS $function$
        BEGIN
            IF $1 IS NULL OR $1 IS DISTINCT FROM NULLIF(current_setting('rystem.tenant_id',true),'')::uuid
                OR $2 IS NULL OR $3 IS NULL OR $3<0 OR $4 IS NULL THEN RETURN false; END IF;
            PERFORM 1 FROM __SCHEMA__.tenants WHERE id=$1 AND active FOR UPDATE;
            IF NOT FOUND THEN RETURN false; END IF;
            PERFORM 1 FROM __SCHEMA__.administrators WHERE tenant_id=$1 AND id=$2 AND version=$3
                AND enabled AND NOT must_change_password FOR UPDATE;
            IF NOT FOUND THEN RETURN false; END IF;
            PERFORM 1 FROM __SCHEMA__.email_api_keys WHERE tenant_id=$1 AND id=$4 FOR UPDATE;
            IF NOT FOUND THEN RETURN false; END IF;
            UPDATE __SCHEMA__.email_api_keys SET revoked_at=greatest(created_at,clock_timestamp())
                WHERE tenant_id=$1 AND id=$4 AND revoked_at IS NULL;
            IF FOUND THEN
                INSERT INTO __SCHEMA__.email_api_key_audit(id,tenant_id,key_id,actor_administrator_id,action)
                    VALUES (gen_random_uuid(),$1,$4,$2,'api_key.revoked');
            END IF;
            RETURN true;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_revoke(uuid,uuid,bigint,uuid) FROM PUBLIC;

        CREATE FUNCTION __SCHEMA__.rystem_api_key_rotate(uuid,uuid,bigint,uuid,uuid,bytea,integer)
        RETURNS timestamptz LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
        AS $function$
        DECLARE
            old_name text;
            old_expiry timestamptz;
            old_created timestamptz;
            instant timestamptz;
            expiration timestamptz;
            senders uuid[];
            groups uuid[];
        BEGIN
            IF $1 IS NULL OR $1 IS DISTINCT FROM NULLIF(current_setting('rystem.tenant_id',true),'')::uuid
                OR $2 IS NULL OR $3 IS NULL OR $3<0 OR $4 IS NULL OR $5 IS NULL
                OR $5='00000000-0000-0000-0000-000000000000' OR $4=$5
                OR $6 IS NULL OR octet_length($6)<>32 OR $7 IS NULL OR $7 NOT BETWEEN 1 AND 365
                THEN RETURN NULL; END IF;
            PERFORM 1 FROM __SCHEMA__.tenants WHERE id=$1 AND active FOR UPDATE;
            IF NOT FOUND THEN RETURN NULL; END IF;
            PERFORM 1 FROM __SCHEMA__.administrators WHERE tenant_id=$1 AND id=$2 AND version=$3
                AND enabled AND NOT must_change_password FOR UPDATE;
            IF NOT FOUND THEN RETURN NULL; END IF;
            SELECT name,expires_at,created_at INTO old_name,old_expiry,old_created
                FROM __SCHEMA__.email_api_keys WHERE tenant_id=$1 AND id=$4 AND revoked_at IS NULL FOR UPDATE;
            IF NOT FOUND OR old_expiry<=clock_timestamp() THEN RETURN NULL; END IF;
            SELECT ARRAY(SELECT target_id FROM __SCHEMA__.email_api_key_grants
                    WHERE tenant_id=$1 AND key_id=$4 AND target_kind=1 ORDER BY target_id),
                ARRAY(SELECT target_id FROM __SCHEMA__.email_api_key_grants
                    WHERE tenant_id=$1 AND key_id=$4 AND target_kind=2 ORDER BY target_id)
                INTO senders,groups;
            -- Nested block rolls back the provisional revocation if issuance is rejected.
            BEGIN
                instant := greatest(old_created,clock_timestamp());
                IF old_expiry<=instant THEN RETURN NULL; END IF;
                UPDATE __SCHEMA__.email_api_keys SET revoked_at=instant
                    WHERE tenant_id=$1 AND id=$4 AND revoked_at IS NULL;
                expiration := __SCHEMA__.rystem_api_key_issue($1,$2,$3,$5,old_name,$6,$7,senders,groups);
                IF expiration IS NULL THEN RAISE SQLSTATE 'P2201' USING MESSAGE='rotation rejected'; END IF;
                UPDATE __SCHEMA__.email_api_keys SET replaced_by=$5 WHERE tenant_id=$1 AND id=$4;
                INSERT INTO __SCHEMA__.email_api_key_audit(id,tenant_id,key_id,actor_administrator_id,action)
                    VALUES (gen_random_uuid(),$1,$4,$2,'api_key.rotated');
                RETURN expiration;
            EXCEPTION WHEN SQLSTATE 'P2201' THEN
                RETURN NULL;
            END;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_rotate(uuid,uuid,bigint,uuid,uuid,bytea,integer) FROM PUBLIC;
        """;
}
