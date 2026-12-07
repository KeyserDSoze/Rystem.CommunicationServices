namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration021
{
    internal const string Sql = """
        CREATE TABLE __SCHEMA__.email_api_keys (
            tenant_id uuid NOT NULL REFERENCES __SCHEMA__.tenants(id),
            id uuid NOT NULL CHECK (id <> '00000000-0000-0000-0000-000000000000'),
            name text COLLATE "C" NOT NULL CHECK (name ~ '^[A-Za-z0-9]([A-Za-z0-9 ._-]{0,78}[A-Za-z0-9])?$'),
            digest bytea NOT NULL CHECK (octet_length(digest)=32),
            created_at timestamptz NOT NULL,
            expires_at timestamptz NOT NULL CHECK (expires_at > created_at AND expires_at <= created_at + interval '8760 hours'),
            PRIMARY KEY (tenant_id,id),
            UNIQUE (id)
        );
        CREATE TABLE __SCHEMA__.email_api_key_grants (
            tenant_id uuid NOT NULL,
            key_id uuid NOT NULL,
            target_kind smallint NOT NULL CHECK (target_kind IN (1,2)),
            target_id uuid NOT NULL,
            sender_id uuid GENERATED ALWAYS AS (CASE WHEN target_kind=1 THEN target_id ELSE NULL END) STORED,
            group_id uuid GENERATED ALWAYS AS (CASE WHEN target_kind=2 THEN target_id ELSE NULL END) STORED,
            PRIMARY KEY (tenant_id,key_id,target_kind,target_id),
            FOREIGN KEY (tenant_id,key_id) REFERENCES __SCHEMA__.email_api_keys(tenant_id,id),
            FOREIGN KEY (tenant_id,sender_id) REFERENCES __SCHEMA__.email_senders(tenant_id,id),
            FOREIGN KEY (tenant_id,group_id) REFERENCES __SCHEMA__.email_sender_groups(tenant_id,id)
        );
        CREATE TABLE __SCHEMA__.email_api_key_audit (
            id uuid PRIMARY KEY,
            tenant_id uuid NOT NULL,
            key_id uuid NOT NULL,
            actor_administrator_id uuid NOT NULL,
            action text NOT NULL CHECK (action='api_key.issued'),
            occurred_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (tenant_id,key_id) REFERENCES __SCHEMA__.email_api_keys(tenant_id,id),
            FOREIGN KEY (tenant_id,actor_administrator_id) REFERENCES __SCHEMA__.administrators(tenant_id,id)
        );
        CREATE INDEX email_api_key_audit_tenant ON __SCHEMA__.email_api_key_audit(tenant_id,occurred_at);
        ALTER TABLE __SCHEMA__.email_api_keys ENABLE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_api_keys
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true),'')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true),'')::uuid);
        ALTER TABLE __SCHEMA__.email_api_key_grants ENABLE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_api_key_grants
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true),'')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true),'')::uuid);
        ALTER TABLE __SCHEMA__.email_api_key_audit ENABLE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_api_key_audit
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true),'')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true),'')::uuid);
        REVOKE ALL ON __SCHEMA__.email_api_keys,__SCHEMA__.email_api_key_grants,__SCHEMA__.email_api_key_audit FROM PUBLIC;

        -- The runtime cannot insert into any of these tables independently. Issuance is one atomic operation.
        CREATE FUNCTION __SCHEMA__.rystem_api_key_issue(uuid,uuid,bigint,uuid,text,bytea,integer,uuid[],uuid[])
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
                OR (SELECT count(*) FROM __SCHEMA__.email_api_keys WHERE tenant_id=$1 AND expires_at>clock_timestamp())>=100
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
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_api_key_issue(uuid,uuid,bigint,uuid,text,bytea,integer,uuid[],uuid[]) FROM PUBLIC;
        """;
}
