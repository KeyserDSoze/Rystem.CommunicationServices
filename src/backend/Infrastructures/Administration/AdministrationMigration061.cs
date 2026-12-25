namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration061
{
    internal const string Sql = """
        -- Direct-MX delivery (002, ADR 0268): platform settings, sending addresses, delivery hosts and their checks,
        -- shared limits and sender readiness. No runtime role reads or writes these tables.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_direct_settings (
            singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
            enabled boolean NOT NULL DEFAULT false,
            bounce_host text,
            spf_include text,
            return_path_label text NOT NULL DEFAULT 'bounce' CHECK (return_path_label ~ '^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$'),
            probe_domains text[] NOT NULL DEFAULT '{}' CHECK (cardinality(probe_domains) <= 5),
            blocklists text[] NOT NULL DEFAULT '{zen.spamhaus.org}' CHECK (cardinality(blocklists) BETWEEN 1 AND 5),
            destination_sessions integer NOT NULL DEFAULT 2 CHECK (destination_sessions BETWEEN 1 AND 100),
            destination_per_minute integer NOT NULL DEFAULT 30 CHECK (destination_per_minute BETWEEN 1 AND 10000),
            address_sessions integer NOT NULL DEFAULT 20 CHECK (address_sessions BETWEEN 1 AND 1000),
            tenant_concurrent integer NOT NULL DEFAULT 10 CHECK (tenant_concurrent BETWEEN 1 AND 1000),
            tenant_per_minute integer NOT NULL DEFAULT 100 CHECK (tenant_per_minute BETWEEN 1 AND 100000),
            warmup_caps integer[] NOT NULL DEFAULT '{50,100,200,400,600,1000,1500,3000,10000,25000,50000}'
                CHECK (cardinality(warmup_caps) BETWEEN 1 AND 11 AND 0 < ALL (warmup_caps)),
            revision bigint NOT NULL DEFAULT 1,
            -- Changes whenever something the checks depend on changes: earlier results no longer count.
            checks_revision bigint NOT NULL DEFAULT 1,
            preflight_requested_at timestamptz
        );
        INSERT INTO __SCHEMA__.email_direct_settings DEFAULT VALUES ON CONFLICT DO NOTHING;

        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_direct_addresses (
            id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
            public_address text NOT NULL UNIQUE,
            local_address text NOT NULL,
            ehlo_name text NOT NULL,
            enabled boolean NOT NULL DEFAULT true,
            paused boolean NOT NULL DEFAULT false,
            static_confirmed boolean NOT NULL DEFAULT false,
            warmup_started_on date,
            revision bigint NOT NULL DEFAULT 1,
            checks_revision bigint NOT NULL DEFAULT 1,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );

        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_delivery_nodes (
            name text PRIMARY KEY CHECK (name ~ '^[a-z0-9][a-z0-9.-]{0,62}$'),
            local_addresses text[] NOT NULL,
            kinds integer[] NOT NULL,
            seen_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );

        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_delivery_preflights (
            node text NOT NULL,
            address_id uuid NOT NULL REFERENCES __SCHEMA__.email_direct_addresses(id) ON DELETE CASCADE,
            claimed_at timestamptz,
            checked_at timestamptz,
            address_revision bigint,
            checks_revision bigint,
            passed boolean NOT NULL DEFAULT false,
            checks jsonb,
            PRIMARY KEY (node, address_id)
        );

        -- One row per reserved attempt: sessions, minute rates and warm-up are counted from these.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_direct_attempts (
            lease_id uuid PRIMARY KEY,
            tenant_id uuid NOT NULL REFERENCES __SCHEMA__.tenants(id) ON DELETE CASCADE,
            address_id uuid NOT NULL REFERENCES __SCHEMA__.email_direct_addresses(id) ON DELETE CASCADE,
            destination text NOT NULL,
            node text NOT NULL,
            started_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            handed_off_at timestamptz,
            released_at timestamptz,
            expires_at timestamptz NOT NULL
        );
        CREATE INDEX IF NOT EXISTS email_direct_attempts_address ON __SCHEMA__.email_direct_attempts(address_id, started_at);
        CREATE INDEX IF NOT EXISTS email_direct_attempts_tenant ON __SCHEMA__.email_direct_attempts(tenant_id, started_at);
        CREATE INDEX IF NOT EXISTS email_direct_attempts_started ON __SCHEMA__.email_direct_attempts(started_at);

        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_direct_cooldowns (
            address_id uuid NOT NULL REFERENCES __SCHEMA__.email_direct_addresses(id) ON DELETE CASCADE,
            destination text NOT NULL,
            until_at timestamptz NOT NULL,
            strikes integer NOT NULL,
            PRIMARY KEY (address_id, destination)
        );

        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_sender_readiness (
            tenant_id uuid NOT NULL,
            domain_id uuid NOT NULL,
            missing text[] NOT NULL DEFAULT '{}',
            checked_at timestamptz,
            checks_revision bigint,
            lease_id uuid,
            lease_until timestamptz,
            next_check_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (tenant_id, domain_id),
            FOREIGN KEY (tenant_id, domain_id) REFERENCES __SCHEMA__.email_domains(tenant_id, id) ON DELETE CASCADE
        );
        REVOKE ALL ON __SCHEMA__.email_direct_settings, __SCHEMA__.email_direct_addresses,
            __SCHEMA__.email_delivery_nodes, __SCHEMA__.email_delivery_preflights, __SCHEMA__.email_direct_attempts,
            __SCHEMA__.email_direct_cooldowns, __SCHEMA__.email_sender_readiness FROM PUBLIC;

        ALTER TABLE __SCHEMA__.email_transport_policies ADD COLUMN IF NOT EXISTS direct_paused boolean NOT NULL DEFAULT false;
        ALTER TABLE __SCHEMA__.email_outbox_deliveries
            ADD COLUMN IF NOT EXISTS tls text CHECK (tls IN ('none', 'unverified', 'verified')),
            ADD COLUMN IF NOT EXISTS sending_address_id uuid;
        ALTER TABLE __SCHEMA__.email_transport_audit
            DROP CONSTRAINT IF EXISTS email_transport_audit_action_check,
            ADD CONSTRAINT email_transport_audit_action_check CHECK (action IN ('transport.saved', 'transport.tested',
                'policy.saved', 'platform_relay.saved', 'platform_relay.tested', 'message.test_sent',
                'direct.settings_saved', 'direct.enabled', 'direct.disabled', 'direct.address_saved',
                'direct.preflight_requested', 'direct.paused', 'direct.resumed'));
        -- Helpers. No role is granted them.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_direct_allowed(uuid) RETURNS boolean
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
            SELECT EXISTS (SELECT 1 FROM __SCHEMA__.email_direct_settings s
                JOIN __SCHEMA__.email_transport_policies p ON p.tenant_id = $1 WHERE s.enabled AND p.allow_direct)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_direct_allowed(uuid) FROM PUBLIC;

        -- tenant, domain. The conditions under which the domain's key may sign now.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_direct_dkim_current(uuid, uuid) RETURNS boolean
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
            SELECT EXISTS (SELECT 1 FROM __SCHEMA__.email_domains d
                JOIN __SCHEMA__.email_dkim_keys k ON k.tenant_id = d.tenant_id AND k.domain_id = d.id
                WHERE d.tenant_id = $1 AND d.id = $2 AND d.claimed AND d.enabled AND NOT d.retired
                    AND d.verified_until > clock_timestamp() AND k.lifecycle_state = 'active'
                    AND k.publication_domain_version >= d.dkim_proof_floor
                    AND k.publication_verified_until > clock_timestamp())
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_direct_dkim_current(uuid, uuid) FROM PUBLIC;

        -- tenant, domain. Ready for direct delivery: records checked in the last day against the current platform
        -- values, none missing, and a published key (002-FR-041).
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_direct_domain_ready(uuid, uuid) RETURNS boolean
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
            SELECT __SCHEMA__.rystem_direct_dkim_current($1, $2)
                AND EXISTS (SELECT 1 FROM __SCHEMA__.email_sender_readiness r
                    JOIN __SCHEMA__.email_direct_settings s ON s.checks_revision = r.checks_revision
                    WHERE r.tenant_id = $1 AND r.domain_id = $2 AND cardinality(r.missing) = 0
                        AND r.checked_at > clock_timestamp() - interval '24 hours')
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_direct_domain_ready(uuid, uuid) FROM PUBLIC;

        -- address, delivery host. Enabled, not paused, and passed by that host in the last day.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_direct_address_usable(uuid, text) RETURNS boolean
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
            SELECT EXISTS (SELECT 1 FROM __SCHEMA__.email_direct_addresses a
                JOIN __SCHEMA__.email_delivery_preflights p ON p.address_id = a.id AND p.node = $2
                JOIN __SCHEMA__.email_direct_settings s ON s.checks_revision = p.checks_revision
                WHERE a.id = $1 AND a.enabled AND NOT a.paused AND p.passed AND p.address_revision = a.checks_revision
                    AND p.checked_at > clock_timestamp() - interval '24 hours')
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_direct_address_usable(uuid, text) FROM PUBLIC;

        -- Direct delivery sends one unit for each recipient; every enqueue path inserts recipients here.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_direct_unit_split() RETURNS trigger
            LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $function$
            DECLARE unit uuid;
            BEGIN
                IF EXISTS (SELECT 1 FROM __SCHEMA__.email_outbox_recipients r WHERE r.tenant_id = NEW.tenant_id
                        AND r.message_id = NEW.message_id AND r.delivery_id = NEW.delivery_id) THEN
                    INSERT INTO __SCHEMA__.email_outbox_deliveries(tenant_id, message_id, kind, expires_at)
                        SELECT d.tenant_id, d.message_id, d.kind, d.expires_at FROM __SCHEMA__.email_outbox_deliveries d
                        WHERE d.tenant_id = NEW.tenant_id AND d.message_id = NEW.message_id AND d.id = NEW.delivery_id
                            AND d.kind = 3
                        RETURNING id INTO unit;
                    IF unit IS NOT NULL THEN NEW.delivery_id := unit; END IF;
                END IF;
                RETURN NEW;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_direct_unit_split() FROM PUBLIC;
        DROP TRIGGER IF EXISTS direct_unit_split ON __SCHEMA__.email_outbox_recipients;
        CREATE TRIGGER direct_unit_split BEFORE INSERT ON __SCHEMA__.email_outbox_recipients
            FOR EACH ROW EXECUTE FUNCTION __SCHEMA__.rystem_direct_unit_split();

        -- What an organization may select includes whether the platform has turned direct delivery on.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_transport_read(uuid, uuid, bigint)
            RETURNS TABLE (selected_kind smallint, relay_host text, relay_port integer, relay_tls smallint,
                relay_username text, return_path_mode smallint, retry_window_hours integer, revision bigint,
                allow_platform_relay boolean, allow_tenant_relay boolean, allow_direct boolean, policy_revision bigint)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT c.selected_kind, c.relay_host, c.relay_port, c.relay_tls, c.relay_username,
                COALESCE(c.return_path_mode, 1::smallint), COALESCE(c.retry_window_hours, 120), COALESCE(c.revision, 0),
                COALESCE(p.allow_platform_relay, true), COALESCE(p.allow_tenant_relay, true),
                __SCHEMA__.rystem_direct_allowed($1), COALESCE(p.revision, 0)
            FROM (SELECT 1) one
            LEFT JOIN __SCHEMA__.email_transport_configurations c ON c.tenant_id = $1
            LEFT JOIN __SCHEMA__.email_transport_policies p ON p.tenant_id = $1
            WHERE __SCHEMA__.rystem_transport_admin($1, $2, $3)
            $function$;
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_transport_selection(uuid)
            RETURNS TABLE (selected_kind smallint, relay_configured boolean, return_path_mode smallint,
                retry_window_hours integer, revision bigint, allow_platform_relay boolean, allow_tenant_relay boolean,
                allow_direct boolean, policy_revision bigint)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT c.selected_kind, c.relay_host IS NOT NULL, COALESCE(c.return_path_mode, 1::smallint),
                COALESCE(c.retry_window_hours, 120), COALESCE(c.revision, 0), COALESCE(p.allow_platform_relay, true),
                COALESCE(p.allow_tenant_relay, true), __SCHEMA__.rystem_direct_allowed($1), COALESCE(p.revision, 0)
            FROM __SCHEMA__.tenants t
            LEFT JOIN __SCHEMA__.email_transport_configurations c ON c.tenant_id = t.id
            LEFT JOIN __SCHEMA__.email_transport_policies p ON p.tenant_id = t.id
            WHERE t.id = $1 AND t.active AND $1 = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid
            $function$;

        -- As at schema 47, and direct delivery may be selected when it is allowed.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_transport_save(uuid, uuid, bigint, smallint, text, integer,
            smallint, text, bytea, text, smallint, integer, bigint) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE saved __SCHEMA__.email_transport_configurations%ROWTYPE;
            BEGIN
                IF NOT __SCHEMA__.rystem_transport_admin($1, $2, $3) THEN RETURN 1; END IF;
                IF $4 IS NULL OR $4 NOT IN (1, 2, 3) OR $11 IS DISTINCT FROM 1 OR $12 IS NULL OR $12 NOT BETWEEN 1 AND 120
                    OR $13 IS NULL OR $13 < 0 THEN RETURN 5; END IF;
                PERFORM pg_advisory_xact_lock(hashtextextended('rystem.transport:' || $1::text, 0));
                SELECT c.* INTO saved FROM __SCHEMA__.email_transport_configurations c WHERE c.tenant_id = $1 FOR UPDATE;
                IF COALESCE(saved.revision, 0) <> $13 THEN RETURN 2; END IF;
                IF $4 = 3 AND NOT __SCHEMA__.rystem_direct_allowed($1) THEN RETURN 3; END IF;
                IF $4 < 3 AND EXISTS (SELECT 1 FROM __SCHEMA__.email_transport_policies p WHERE p.tenant_id = $1
                        AND NOT CASE $4 WHEN 1 THEN p.allow_platform_relay ELSE p.allow_tenant_relay END) THEN RETURN 3; END IF;
                -- A saved password stays only with the destination and user it was entered for.
                IF $5 IS NOT NULL AND $9 IS NULL AND (saved.relay_secret IS NULL
                        OR (saved.relay_host, saved.relay_port, saved.relay_tls, saved.relay_username)
                            IS DISTINCT FROM ($5, $6, $7, $8)) THEN RETURN 6; END IF;
                IF $4 = 2 AND $5 IS NULL AND saved.relay_host IS NULL THEN RETURN 4; END IF;
                IF $9 IS NOT NULL AND ($5 IS NULL OR $6 IS NULL OR $7 IS NULL OR $8 IS NULL OR $10 IS NULL) THEN RETURN 5; END IF;
                IF saved.tenant_id IS NULL THEN
                    INSERT INTO __SCHEMA__.email_transport_configurations (tenant_id, selected_kind, relay_host, relay_port,
                        relay_tls, relay_username, relay_secret, relay_key_id, relay_credential_revision, return_path_mode,
                        retry_window_hours, revision)
                    VALUES ($1, $4, $5, $6, $7, $8, $9, $10, CASE WHEN $9 IS NULL THEN NULL ELSE 1 END, $11, $12, 1);
                ELSE
                    UPDATE __SCHEMA__.email_transport_configurations c SET selected_kind = $4, return_path_mode = $11,
                        retry_window_hours = $12, revision = $13 + 1, updated_at = clock_timestamp(),
                        relay_host = COALESCE($5, c.relay_host), relay_port = COALESCE($6, c.relay_port),
                        relay_tls = COALESCE($7, c.relay_tls), relay_username = COALESCE($8, c.relay_username),
                        relay_secret = COALESCE($9, c.relay_secret), relay_key_id = COALESCE($10, c.relay_key_id),
                        relay_credential_revision = CASE WHEN $9 IS NULL THEN c.relay_credential_revision ELSE $13 + 1 END
                    WHERE c.tenant_id = $1;
                END IF;
                INSERT INTO __SCHEMA__.email_transport_audit (tenant_id, actor_tenant_id, actor_administrator_id, action, selected_kind)
                VALUES ($1, $1, $2, 'transport.saved', $4);
                RETURN 0;
            END
            $function$;

        -- As at schema 47; direct delivery can be allowed once the platform has turned it on.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_transport_policy_save(uuid, uuid, bigint, uuid, boolean,
            boolean, boolean, bigint) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE current_revision bigint; direct boolean;
            BEGIN
                IF NOT __SCHEMA__.rystem_platform_admin($1, $2, $3) THEN RETURN 1; END IF;
                IF $5 IS NULL OR $6 IS NULL OR $7 IS NULL OR $8 IS NULL OR $8 < 0 THEN RETURN 5; END IF;
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $4 FOR SHARE;
                IF NOT FOUND THEN RETURN 7; END IF;
                PERFORM pg_advisory_xact_lock(hashtextextended('rystem.transport.policy:' || $4::text, 0));
                SELECT p.revision, p.allow_direct INTO current_revision, direct
                    FROM __SCHEMA__.email_transport_policies p WHERE p.tenant_id = $4 FOR UPDATE;
                IF COALESCE(current_revision, 0) <> $8 THEN RETURN 2; END IF;
                IF $7 AND NOT COALESCE(direct, false)
                    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_direct_settings s WHERE s.enabled) THEN RETURN 3; END IF;
                INSERT INTO __SCHEMA__.email_transport_policies (tenant_id, allow_platform_relay, allow_tenant_relay, allow_direct, revision)
                VALUES ($4, $5, $6, $7, $8 + 1)
                ON CONFLICT (tenant_id) DO UPDATE SET allow_platform_relay = $5, allow_tenant_relay = $6, allow_direct = $7,
                    revision = $8 + 1, updated_at = clock_timestamp();
                INSERT INTO __SCHEMA__.email_transport_audit (tenant_id, actor_tenant_id, actor_administrator_id, action)
                VALUES ($4, $1, $2, 'policy.saved');
                RETURN 0;
            END
            $function$;

        -- As at schema 58 and 56: direct delivery is accepted when allowed and the sender domain is ready
        -- (status 10 for the API, 15 for a portal test).
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_outbox_enqueue(
            uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[])
        RETURNS TABLE (status integer,message_id uuid)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
        DECLARE prior __SCHEMA__.email_outbox%ROWTYPE; admission integer; new_id uuid; unit_id uuid;
            selected smallint; window_hours integer;
        BEGIN
            -- The application validates full canonical mailbox, Unicode and fingerprint semantics.
            IF $12 IS NULL OR length($12)>128 OR $12 COLLATE "C" !~ '^[A-Za-z0-9._-]{1,128}$'
                OR $13 IS NULL OR octet_length($13)<>32 OR $14 IS NULL
                OR cardinality($14) NOT BETWEEN 1 AND 20 OR array_ndims($14) IS DISTINCT FROM 1
                OR $15 IS NULL OR octet_length($15) NOT BETWEEN 1 AND 200
                OR ($16 IS NOT NULL AND octet_length($16) NOT BETWEEN 1 AND 32768)
                OR ($17 IS NOT NULL AND octet_length($17) NOT BETWEEN 1 AND 32768)
                OR ($16 IS NULL AND $17 IS NULL)
                OR $18 IS NULL OR $18 NOT IN (1,2,3)
                OR ($18=1 AND $17 IS NOT NULL) OR ($18=2 AND $17 IS NULL)
                OR ($18<3 AND ($19 IS NOT NULL OR $20 IS NOT NULL OR $21 IS NOT NULL))
                OR ($18=3 AND ($19 IS NULL OR $20 IS NULL OR $19 NOT BETWEEN 1 AND 20 OR $20 NOT BETWEEN 0 AND 20
                    OR $19+$20>cardinality($14)
                    -- v3 needs at least one Cc, Bcc or Reply-To address.
                    OR ($19=cardinality($14) AND $21 IS NULL)))
                OR ($21 IS NOT NULL AND (cardinality($21) NOT BETWEEN 1 AND 5 OR array_ndims($21) IS DISTINCT FROM 1))
                OR $15 ~ '[[:cntrl:]]'
                OR COALESCE(strpos($16,chr(13)),0)>0 OR COALESCE(strpos($17,chr(13)),0)>0
                THEN RETURN QUERY SELECT 0,NULL::uuid; RETURN; END IF;
            IF EXISTS (SELECT 1 FROM unnest($14||COALESCE($21,ARRAY[]::text[])) AS v(address)
                    WHERE address IS NULL OR octet_length(address) NOT BETWEEN 3 AND 254 OR address ~ '[[:space:][:cntrl:]]')
                OR (SELECT count(DISTINCT address COLLATE "C") FROM unnest($14) AS v(address))<>cardinality($14)
                OR (SELECT count(DISTINCT address COLLATE "C") FROM unnest($21) AS v(address))<>COALESCE(cardinality($21),0)
                THEN RETURN QUERY SELECT 0,NULL::uuid; RETURN; END IF;

            PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id=$1 AND t.active FOR UPDATE;
            IF NOT FOUND OR NOT __SCHEMA__.rystem_api_key_send_current($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)
                THEN RETURN QUERY SELECT 0,NULL::uuid; RETURN; END IF;
            SELECT * INTO prior FROM __SCHEMA__.email_outbox e
                WHERE e.tenant_id=$1 AND e.key_id=$2 AND e.idempotency_key=$12 COLLATE "C";
            IF FOUND THEN
                IF prior.request_fingerprint IS NULL AND prior.fingerprint=$13 AND prior.fingerprint_version=$18 AND prior.sender_id=$3 AND prior.domain_id=$4
                    AND prior.sender_address=$5 COLLATE "C" AND prior.domain_name=$6 COLLATE "C"
                    AND (prior.payload_purged_at IS NOT NULL OR
                        (prior.recipients=$14 COLLATE "C" AND prior.subject=$15 COLLATE "C"
                            AND prior.text_body COLLATE "C" IS NOT DISTINCT FROM $16 COLLATE "C"
                            AND prior.html_body COLLATE "C" IS NOT DISTINCT FROM $17 COLLATE "C"
                            AND prior.to_count IS NOT DISTINCT FROM $19
                            AND prior.cc_count IS NOT DISTINCT FROM $20
                            AND prior.reply_to IS NOT DISTINCT FROM $21 COLLATE "C"))
                    THEN RETURN QUERY SELECT 2,prior.id;
                    ELSE RETURN QUERY SELECT 3,NULL::uuid;
                END IF;
                RETURN;
            END IF;
            -- The kind is chosen at acceptance (002-FR-001); the same rule as TransportRules.Evaluate.
            SELECT c.selected_kind, c.retry_window_hours INTO selected, window_hours
                FROM __SCHEMA__.email_transport_configurations c
                LEFT JOIN __SCHEMA__.email_transport_policies p ON p.tenant_id=c.tenant_id
                WHERE c.tenant_id=$1 AND (c.selected_kind=1 AND COALESCE(p.allow_platform_relay,true)
                    OR c.selected_kind=2 AND COALESCE(p.allow_tenant_relay,true) AND c.relay_secret IS NOT NULL
                    OR c.selected_kind=3 AND __SCHEMA__.rystem_direct_allowed($1));
            IF NOT FOUND THEN RETURN QUERY SELECT 7,NULL::uuid; RETURN; END IF;
            -- Direct delivery is accepted only from a ready domain (002-FR-041).
            IF selected=3 AND NOT __SCHEMA__.rystem_direct_domain_ready($1,$4)
                THEN RETURN QUERY SELECT 10,NULL::uuid; RETURN; END IF;
            IF EXISTS (SELECT 1 FROM __SCHEMA__.email_bounce_holds h WHERE h.tenant_id=$1)
                THEN RETURN QUERY SELECT 5,NULL::uuid; RETURN; END IF;
            IF EXISTS (SELECT 1 FROM __SCHEMA__.email_recipient_suppressions s
                WHERE s.tenant_id=$1 AND s.address=ANY(ARRAY(SELECT lower(v.address COLLATE "C") FROM unnest($14) AS v(address))))
                THEN RETURN QUERY SELECT 6,NULL::uuid; RETURN; END IF;
            -- Capacity bounds unfinished work; finished rows are bounded by retention.
            IF (SELECT count(*) FROM __SCHEMA__.email_outbox e
                    WHERE e.tenant_id=$1 AND e.state IN ('pending','leased','handing_off'))>=10000
                THEN RETURN QUERY SELECT 5,NULL::uuid; RETURN; END IF;
            admission := __SCHEMA__.rystem_api_key_send_reserve($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11);
            IF admission<>1 THEN
                RETURN QUERY SELECT CASE WHEN admission=2 THEN 4 ELSE 0 END,NULL::uuid;
                RETURN;
            END IF;
            -- Any insert error aborts the same transaction, including quota mutations.
            new_id := gen_random_uuid();
            unit_id := gen_random_uuid();
            INSERT INTO __SCHEMA__.email_outbox(tenant_id,id,key_id,sender_id,domain_id,sender_address,domain_name,
                tenant_version,sender_version,domain_version,group_id,group_version,idempotency_key,fingerprint,
                fingerprint_version,recipients,subject,text_body,html_body,to_count,cc_count,reply_to,from_display_name)
                VALUES ($1,new_id,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$18,$14,$15,$16,$17,$19,$20,$21,
                    -- The name in force at acceptance; a later rename does not change this message.
                    (SELECT s.display_name FROM __SCHEMA__.email_senders s WHERE s.tenant_id=$1 AND s.id=$3));
            INSERT INTO __SCHEMA__.email_outbox_deliveries(tenant_id,message_id,id,kind,expires_at)
                VALUES ($1,new_id,unit_id,selected,clock_timestamp()+make_interval(hours=>window_hours));
            INSERT INTO __SCHEMA__.email_outbox_recipients(tenant_id,message_id,ordinal,delivery_id)
                SELECT $1,new_id,g.ordinal,unit_id FROM generate_subscripts($14,1) AS g(ordinal);
            RETURN QUERY SELECT 1,new_id;
        END
        $function$;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_admin_outbox_test_enqueue(uuid, uuid, bigint, uuid, text, text,
            bytea, text, text, text)
            RETURNS TABLE (status integer, message_id uuid, retry_seconds integer)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            #variable_conflict use_column
            DECLARE sender record; selected smallint; window_hours integer; used integer; oldest timestamptz;
                instant timestamptz; budget_start timestamptz; budget_used integer; new_id uuid; unit_id uuid;
            BEGIN
                IF NOT __SCHEMA__.rystem_transport_admin($1, $2, $3)
                    THEN RETURN QUERY SELECT 1, NULL::uuid, NULL::integer; RETURN; END IF;
                IF $5 IS NULL OR $6 IS NULL OR $6 COLLATE "C" !~ '^[A-Za-z0-9._-]{1,128}$'
                    OR $7 IS NULL OR octet_length($7) <> 32
                    OR $8 IS NULL OR octet_length($8) NOT BETWEEN 3 AND 254 OR $8 ~ '[[:space:][:cntrl:]]'
                    OR $9 IS NULL OR octet_length($9) NOT BETWEEN 1 AND 200 OR $9 ~ '[[:cntrl:]]'
                    OR $10 IS NULL OR octet_length($10) NOT BETWEEN 1 AND 32768 OR strpos($10, chr(13)) > 0
                    THEN RETURN QUERY SELECT 9, NULL::uuid, NULL::integer; RETURN; END IF;
                -- The same tenant lock as API acceptance, so limits, suppression and authorization cannot race.
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 AND t.active FOR UPDATE;
                IF NOT FOUND THEN RETURN QUERY SELECT 1, NULL::uuid, NULL::integer; RETURN; END IF;
                SELECT * INTO sender FROM __SCHEMA__.rystem_outbox_sender_snapshot($1, $4) s
                    WHERE s.address COLLATE "C" = $5 COLLATE "C";
                IF NOT FOUND THEN RETURN QUERY SELECT 2, NULL::uuid, NULL::integer; RETURN; END IF;
                SELECT c.selected_kind, c.retry_window_hours INTO selected, window_hours
                    FROM __SCHEMA__.email_transport_configurations c
                    LEFT JOIN __SCHEMA__.email_transport_policies p ON p.tenant_id = c.tenant_id
                    WHERE c.tenant_id = $1 AND (c.selected_kind = 1 AND COALESCE(p.allow_platform_relay, true)
                        OR c.selected_kind = 2 AND COALESCE(p.allow_tenant_relay, true) AND c.relay_secret IS NOT NULL
                        OR c.selected_kind = 3 AND __SCHEMA__.rystem_direct_allowed($1));
                IF NOT FOUND THEN RETURN QUERY SELECT 3, NULL::uuid, NULL::integer; RETURN; END IF;
                IF selected = 3 AND NOT __SCHEMA__.rystem_direct_domain_ready($1, sender.domain_id)
                    THEN RETURN QUERY SELECT 15, NULL::uuid, NULL::integer; RETURN; END IF;
                IF EXISTS (SELECT 1 FROM __SCHEMA__.email_bounce_holds h WHERE h.tenant_id = $1)
                    THEN RETURN QUERY SELECT 5, NULL::uuid, NULL::integer; RETURN; END IF;
                IF EXISTS (SELECT 1 FROM __SCHEMA__.email_recipient_suppressions s
                        WHERE s.tenant_id = $1 AND s.address = lower($8 COLLATE "C"))
                    THEN RETURN QUERY SELECT 4, NULL::uuid, NULL::integer; RETURN; END IF;
                instant := clock_timestamp();
                SELECT count(*), min(e.created_at) INTO used, oldest FROM __SCHEMA__.email_outbox e
                    WHERE e.tenant_id = $1 AND e.origin = 'portal_test' AND e.created_at > instant - interval '1 hour';
                IF used >= 10 THEN
                    RETURN QUERY SELECT 6, NULL::uuid,
                        ceil(extract(epoch FROM oldest + interval '1 hour' - instant))::integer;
                    RETURN;
                END IF;
                IF (SELECT count(*) FROM __SCHEMA__.email_outbox e
                        WHERE e.tenant_id = $1 AND e.state IN ('pending', 'leased', 'handing_off')) >= 10000
                    THEN RETURN QUERY SELECT 8, NULL::uuid, NULL::integer; RETURN; END IF;
                -- The organization's minute budget of API mail; there is no key to charge.
                SELECT b.started_at, b.attempts INTO budget_start, budget_used
                    FROM __SCHEMA__.email_send_tenant_budget b WHERE b.tenant_id = $1;
                IF NOT FOUND OR budget_start <= instant - interval '1 minute' THEN
                    budget_start := instant;
                    budget_used := 0;
                END IF;
                IF budget_used >= 200 THEN RETURN QUERY SELECT 7, NULL::uuid, NULL::integer; RETURN; END IF;
                INSERT INTO __SCHEMA__.email_send_tenant_budget(tenant_id, started_at, attempts)
                    VALUES ($1, budget_start, budget_used + 1)
                    ON CONFLICT (tenant_id) DO UPDATE SET started_at = EXCLUDED.started_at, attempts = EXCLUDED.attempts;
                new_id := gen_random_uuid();
                unit_id := gen_random_uuid();
                INSERT INTO __SCHEMA__.email_outbox(tenant_id, id, origin, sender_id, domain_id, sender_address,
                        domain_name, tenant_version, sender_version, domain_version, idempotency_key, fingerprint,
                        fingerprint_version, recipients, subject, text_body, from_display_name)
                    VALUES ($1, new_id, 'portal_test', $4, sender.domain_id, sender.address, sender.domain_name,
                        sender.tenant_version, sender.sender_version, sender.domain_version, $6, $7, 1,
                        ARRAY[$8], $9, $10,
                        (SELECT s.display_name FROM __SCHEMA__.email_senders s WHERE s.tenant_id = $1 AND s.id = $4));
                INSERT INTO __SCHEMA__.email_outbox_deliveries(tenant_id, message_id, id, kind, expires_at)
                    VALUES ($1, new_id, unit_id, selected, instant + make_interval(hours => window_hours));
                INSERT INTO __SCHEMA__.email_outbox_recipients(tenant_id, message_id, ordinal, delivery_id)
                    VALUES ($1, new_id, 1, unit_id);
                -- No address in the audit.
                INSERT INTO __SCHEMA__.email_transport_audit (tenant_id, actor_tenant_id, actor_administrator_id, action,
                        selected_kind, message_id)
                    VALUES ($1, $1, $2, 'message.test_sent', selected, new_id);
                RETURN QUERY SELECT 0, new_id, NULL::integer;
            END
            $function$;

        -- As at schema 56; direct delivery is a route when it is allowed.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_route(uuid, uuid, uuid, uuid)
            RETURNS TABLE (status integer, relay_host text, relay_port integer, relay_tls smallint, relay_username text,
                relay_secret bytea, relay_key_id text, relay_credential_revision bigint, revision bigint)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE item __SCHEMA__.email_outbox%ROWTYPE;
            BEGIN
                -- Tenant-first lock order, consistent with authorization and enqueue.
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 FOR UPDATE;
                SELECT e.* INTO item FROM __SCHEMA__.email_outbox e
                    JOIN __SCHEMA__.email_outbox_deliveries d ON d.tenant_id = e.tenant_id AND d.message_id = e.id
                    WHERE e.tenant_id = $1 AND e.id = $2 AND d.id = $3 AND d.lease_id = $4 AND d.state = 'leased'
                        AND d.lease_until > clock_timestamp()
                    FOR UPDATE OF e;
                IF NOT FOUND THEN RETURN; END IF;
                IF NOT __SCHEMA__.rystem_outbox_send_current(item.tenant_id, item.id) THEN
                    PERFORM __SCHEMA__.rystem_delivery_fail($1, $2, 'authorization_denied');
                    RETURN;
                END IF;
                -- A suppressed recipient stops an unsent message even while its relay cannot be reached.
                IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_outbox_deliveries d
                        WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.return_path_token IS NOT NULL)
                    AND (EXISTS (SELECT 1 FROM __SCHEMA__.email_bounce_holds h WHERE h.tenant_id = $1)
                        OR EXISTS (SELECT 1 FROM __SCHEMA__.email_outbox_recipients r
                            JOIN __SCHEMA__.email_recipient_suppressions s ON s.tenant_id = r.tenant_id
                                AND s.address = lower(item.recipients[r.ordinal] COLLATE "C")
                            WHERE r.tenant_id = $1 AND r.message_id = $2 AND r.state IN ('pending', 'deferred'))) THEN
                    PERFORM __SCHEMA__.rystem_delivery_fail($1, $2, 'recipient_suppressed');
                    RETURN;
                END IF;
                RETURN QUERY SELECT verdict.status,
                CASE WHEN verdict.status = 0 THEN COALESCE(c.relay_host, r.relay_host) END,
                CASE WHEN verdict.status = 0 THEN COALESCE(c.relay_port, r.relay_port) END,
                CASE WHEN verdict.status = 0 THEN COALESCE(c.relay_tls, r.relay_tls) END,
                CASE WHEN verdict.status = 0 THEN COALESCE(c.relay_username, r.relay_username) END,
                CASE WHEN verdict.status = 0 THEN COALESCE(c.relay_secret, r.relay_secret) END,
                CASE WHEN verdict.status = 0 THEN COALESCE(c.relay_key_id, r.relay_key_id) END,
                CASE WHEN verdict.status = 0 THEN COALESCE(c.relay_credential_revision, r.relay_credential_revision) END,
                COALESCE(c.revision, r.revision, 0)
            FROM __SCHEMA__.email_outbox_deliveries d
            LEFT JOIN __SCHEMA__.email_transport_policies p ON p.tenant_id = d.tenant_id
            LEFT JOIN __SCHEMA__.email_transport_configurations c ON c.tenant_id = d.tenant_id AND d.kind = 2
            LEFT JOIN __SCHEMA__.email_platform_relay r ON r.singleton AND d.kind = 1
            CROSS JOIN LATERAL (SELECT CASE
                    WHEN d.kind = 3 THEN CASE WHEN __SCHEMA__.rystem_direct_allowed($1) THEN 0 ELSE 2 END
                    WHEN NOT CASE d.kind WHEN 1 THEN COALESCE(p.allow_platform_relay, true)
                        ELSE COALESCE(p.allow_tenant_relay, true) END THEN 2
                    WHEN d.kind = 2 AND c.relay_secret IS NULL THEN 1
                    ELSE 0 END AS status) verdict
            WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.id = $3 AND d.lease_id = $4 AND d.state = 'leased'
                AND d.lease_until > clock_timestamp();
            END
            $function$;

        -- tenant, message, unit, lease, delivery host, its local addresses. Before a direct attempt: holds a sending
        -- address within every limit, or gives the unit back to wait without counting the attempt (002-FR-028).
        -- status 0: reserved; 1: waits. No row: the lease no longer holds, or the message ended.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_reserve(uuid, uuid, uuid, uuid, text, text[])
            RETURNS TABLE (status integer, address_id uuid, local_address text, public_address text, ehlo_name text,
                return_path_label text, accepted_at timestamptz)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            #variable_conflict use_column
            DECLARE item __SCHEMA__.email_outbox%ROWTYPE; unit __SCHEMA__.email_outbox_deliveries%ROWTYPE;
                settings __SCHEMA__.email_direct_settings%ROWTYPE; chosen record; target text; waiting text;
                delay interval; this_delay interval; this_reason text; usable boolean := false; instant timestamptz;
                today timestamptz; day integer; cap integer; cooling timestamptz;
            BEGIN
                -- Organization, message, unit, then sending address.
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 FOR UPDATE;
                IF NOT FOUND THEN RETURN; END IF;
                SELECT * INTO item FROM __SCHEMA__.email_outbox e WHERE e.tenant_id = $1 AND e.id = $2 FOR UPDATE;
                IF NOT FOUND THEN RETURN; END IF;
                SELECT * INTO unit FROM __SCHEMA__.email_outbox_deliveries d WHERE d.tenant_id = $1 AND d.message_id = $2
                    AND d.id = $3 AND d.lease_id = $4 AND d.state = 'leased' AND d.kind = 3 FOR UPDATE;
                IF NOT FOUND OR unit.lease_until <= clock_timestamp() THEN RETURN; END IF;
                IF NOT __SCHEMA__.rystem_outbox_send_current(item.tenant_id, item.id) THEN
                    PERFORM __SCHEMA__.rystem_delivery_fail($1, $2, 'authorization_denied');
                    RETURN;
                END IF;
                SELECT * INTO settings FROM __SCHEMA__.email_direct_settings s;
                SELECT lower(split_part(item.recipients[r.ordinal], '@', 2)) INTO target
                    FROM __SCHEMA__.email_outbox_recipients r
                    WHERE r.tenant_id = $1 AND r.message_id = $2 AND r.delivery_id = $3 ORDER BY r.ordinal LIMIT 1;
                instant := clock_timestamp();
                delay := interval '1 minute';
                IF NOT settings.enabled THEN waiting := 'direct_disabled';
                ELSIF NOT __SCHEMA__.rystem_direct_allowed($1) THEN waiting := 'transport_not_allowed';
                ELSIF EXISTS (SELECT 1 FROM __SCHEMA__.email_transport_policies p WHERE p.tenant_id = $1 AND p.direct_paused)
                    THEN waiting := 'direct_paused';
                ELSIF NOT __SCHEMA__.rystem_direct_domain_ready($1, item.domain_id) THEN waiting := 'sender_domain_not_ready';
                ELSIF (SELECT count(*) FROM __SCHEMA__.email_direct_attempts x WHERE x.tenant_id = $1
                            AND x.released_at IS NULL AND x.expires_at > instant) >= settings.tenant_concurrent
                    OR (SELECT count(*) FROM __SCHEMA__.email_direct_attempts x WHERE x.tenant_id = $1
                            AND x.started_at > instant - interval '1 minute') >= settings.tenant_per_minute THEN
                    waiting := 'rate_limited';
                    delay := make_interval(secs => 5 + 10 * random());
                ELSE
                    -- All of the host's addresses, in one order, so that two reservations cannot deadlock.
                    PERFORM 1 FROM __SCHEMA__.email_direct_addresses a WHERE a.local_address = ANY($6)
                        ORDER BY a.id FOR NO KEY UPDATE;
                    today := date_trunc('day', instant AT TIME ZONE 'utc') AT TIME ZONE 'utc';
                    FOR chosen IN SELECT a.* FROM __SCHEMA__.email_direct_addresses a
                        WHERE a.local_address = ANY($6) AND __SCHEMA__.rystem_direct_address_usable(a.id, $5)
                        ORDER BY (SELECT count(*) FROM __SCHEMA__.email_direct_attempts x WHERE x.address_id = a.id
                            AND x.released_at IS NULL AND x.expires_at > instant), a.public_address
                    LOOP
                        usable := true;
                        this_reason := NULL;
                        SELECT c.until_at INTO cooling FROM __SCHEMA__.email_direct_cooldowns c
                            WHERE c.address_id = chosen.id AND c.destination = target AND c.until_at > instant;
                        IF FOUND THEN
                            this_reason := 'destination_cooldown';
                            this_delay := greatest(cooling - instant, interval '5 seconds');
                        ELSE
                            day := greatest(1, (instant AT TIME ZONE 'utc')::date - chosen.warmup_started_on + 1);
                            cap := CASE WHEN chosen.warmup_started_on IS NULL THEN NULL
                                ELSE settings.warmup_caps[CASE WHEN day <= 7 THEN day ELSE 8 + (day - 8) / 7 END] END;
                            IF cap IS NOT NULL AND (SELECT count(*) FROM __SCHEMA__.email_direct_attempts x
                                    WHERE x.address_id = chosen.id AND (x.handed_off_at >= today
                                        OR x.handed_off_at IS NULL AND x.released_at IS NULL AND x.expires_at > instant)) >= cap THEN
                                this_reason := 'warmup_limit';
                                this_delay := least(today + interval '1 day' - instant, interval '1 hour');
                            ELSIF (SELECT count(*) FROM __SCHEMA__.email_direct_attempts x WHERE x.address_id = chosen.id
                                        AND x.released_at IS NULL AND x.expires_at > instant) >= settings.address_sessions
                                OR (SELECT count(*) FROM __SCHEMA__.email_direct_attempts x WHERE x.address_id = chosen.id
                                        AND x.destination = target AND x.released_at IS NULL AND x.expires_at > instant)
                                    >= settings.destination_sessions
                                OR (SELECT count(*) FROM __SCHEMA__.email_direct_attempts x WHERE x.address_id = chosen.id
                                        AND x.destination = target AND x.started_at > instant - interval '1 minute')
                                    >= settings.destination_per_minute THEN
                                this_reason := 'rate_limited';
                                this_delay := make_interval(secs => 5 + 10 * random());
                            END IF;
                        END IF;
                        IF this_reason IS NULL THEN
                            INSERT INTO __SCHEMA__.email_direct_attempts(lease_id, tenant_id, address_id, destination,
                                    node, started_at, expires_at)
                                VALUES ($4, $1, chosen.id, target, $5, instant, instant + interval '10 minutes');
                            -- Only the current day and the last minute are ever counted.
                            DELETE FROM __SCHEMA__.email_direct_attempts x WHERE x.lease_id IN (
                                SELECT o.lease_id FROM __SCHEMA__.email_direct_attempts o
                                WHERE o.started_at < instant - interval '48 hours' LIMIT 100 FOR UPDATE SKIP LOCKED);
                            RETURN QUERY SELECT 0, chosen.id, chosen.local_address, chosen.public_address,
                                chosen.ehlo_name, settings.return_path_label, item.created_at;
                            RETURN;
                        END IF;
                        IF waiting IS NULL OR this_delay < delay THEN
                            waiting := this_reason;
                            delay := this_delay;
                        END IF;
                    END LOOP;
                    IF NOT usable THEN waiting := 'no_sending_address'; END IF;
                END IF;
                UPDATE __SCHEMA__.email_outbox_deliveries d SET state = 'pending', attempts = greatest(d.attempts - 1, 0),
                        reason = waiting, next_attempt_at = least(clock_timestamp() + delay, d.expires_at),
                        lease_id = NULL, lease_until = NULL
                    WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.id = $3;
                PERFORM __SCHEMA__.rystem_delivery_refresh($1, $2);
                RETURN QUERY SELECT 1, NULL::uuid, NULL::text, NULL::text, NULL::text, NULL::text, NULL::timestamptz;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_delivery_reserve(uuid, uuid, uuid, uuid, text, text[]) FROM PUBLIC;

        -- tenant, message, unit, lease, TLS level, whether the destination asked to slow down. Frees the session.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_finish(uuid, uuid, uuid, uuid, text, boolean)
            RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE freed record;
            BEGIN
                IF $5 IS NOT NULL AND $5 NOT IN ('none', 'unverified', 'verified') THEN RETURN false; END IF;
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 FOR UPDATE;
                UPDATE __SCHEMA__.email_direct_attempts x SET released_at = clock_timestamp()
                    WHERE x.lease_id = $4 AND x.tenant_id = $1 AND x.released_at IS NULL
                    RETURNING x.address_id, x.destination INTO freed;
                IF NOT FOUND THEN RETURN false; END IF;
                UPDATE __SCHEMA__.email_outbox_deliveries d SET sending_address_id = freed.address_id,
                        tls = COALESCE($5, d.tls)
                    WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.id = $3;
                IF $6 THEN
                    -- Five minutes, doubling while the destination keeps asking, up to an hour.
                    INSERT INTO __SCHEMA__.email_direct_cooldowns AS c (address_id, destination, until_at, strikes)
                        VALUES (freed.address_id, freed.destination, clock_timestamp() + interval '5 minutes', 1)
                        ON CONFLICT (address_id, destination) DO UPDATE SET
                            strikes = CASE WHEN c.until_at < clock_timestamp() - interval '1 hour' THEN 1
                                ELSE least(c.strikes + 1, 5) END,
                            until_at = clock_timestamp() + CASE WHEN c.until_at < clock_timestamp() - interval '1 hour'
                                THEN interval '5 minutes'
                                ELSE least(interval '5 minutes' * power(2, least(c.strikes, 4)), interval '1 hour') END;
                END IF;
                RETURN true;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_delivery_finish(uuid, uuid, uuid, uuid, text, boolean) FROM PUBLIC;

        -- As at schema 56; a direct unit also needs its reservation, its checked address and its ready domain.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_begin(uuid, uuid, uuid, uuid, uuid, bigint, bigint, bigint)
            RETURNS TABLE (return_path_token uuid, ordinals integer[])
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            #variable_conflict use_column
            DECLARE item __SCHEMA__.email_outbox%ROWTYPE; unit __SCHEMA__.email_outbox_deliveries%ROWTYPE;
                suppressed integer[]; handed boolean; token uuid; route record;
            BEGIN
                -- Tenant-first lock order, consistent with authorization and enqueue.
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 FOR UPDATE;
                IF NOT FOUND THEN RETURN; END IF;
                SELECT * INTO item FROM __SCHEMA__.email_outbox e WHERE e.tenant_id = $1 AND e.id = $2 FOR UPDATE;
                IF NOT FOUND THEN RETURN; END IF;
                SELECT * INTO unit FROM __SCHEMA__.email_outbox_deliveries d WHERE d.tenant_id = $1 AND d.message_id = $2
                    AND d.id = $3 AND d.lease_id = $4 AND d.state = 'leased' FOR UPDATE;
                IF NOT FOUND OR unit.lease_until <= clock_timestamp() THEN RETURN; END IF;
                IF NOT __SCHEMA__.rystem_outbox_send_current(item.tenant_id, item.id) THEN
                    PERFORM __SCHEMA__.rystem_delivery_fail($1, $2, 'authorization_denied');
                    RETURN;
                END IF;
                suppressed := ARRAY(SELECT r.ordinal FROM __SCHEMA__.email_outbox_recipients r
                    WHERE r.tenant_id = $1 AND r.message_id = $2 AND r.state IN ('pending', 'deferred')
                        AND (EXISTS (SELECT 1 FROM __SCHEMA__.email_bounce_holds h WHERE h.tenant_id = $1)
                            OR EXISTS (SELECT 1 FROM __SCHEMA__.email_recipient_suppressions s WHERE s.tenant_id = $1
                                AND s.address = lower(item.recipients[r.ordinal] COLLATE "C"))));
                handed := EXISTS (SELECT 1 FROM __SCHEMA__.email_outbox_deliveries d
                    WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.return_path_token IS NOT NULL);
                -- Before anything has left, one suppressed recipient stops the whole message.
                IF NOT handed AND cardinality(suppressed) > 0 THEN
                    PERFORM __SCHEMA__.rystem_delivery_fail($1, $2, 'recipient_suppressed');
                    RETURN;
                END IF;
                SELECT * INTO route FROM __SCHEMA__.rystem_delivery_route($1, $2, $3, $4);
                IF NOT FOUND OR route.status <> 0 OR route.revision IS DISTINCT FROM $8 THEN RETURN; END IF;
                -- The exact signing identity and publication revision, under the same tenant lock.
                IF $5 IS NULL OR $6 IS NULL OR $7 IS NULL OR $6 <> item.domain_version
                    OR NOT __SCHEMA__.rystem_dkim_signing_current(item.tenant_id, item.domain_id, $5, $6, $7)
                    THEN RETURN; END IF;
                IF cardinality(suppressed) > 0 THEN
                    UPDATE __SCHEMA__.email_outbox_recipients r SET state = 'failed', updated_at = clock_timestamp()
                        WHERE r.tenant_id = $1 AND r.message_id = $2 AND r.delivery_id = $3 AND r.ordinal = ANY(suppressed);
                    PERFORM __SCHEMA__.rystem_delivery_settle($1, $2, $3);
                    IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_outbox_recipients r WHERE r.tenant_id = $1
                            AND r.message_id = $2 AND r.delivery_id = $3 AND r.state IN ('pending', 'deferred')) THEN
                        UPDATE __SCHEMA__.email_outbox_deliveries d SET reason = 'recipient_suppressed'
                            WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.id = $3;
                        PERFORM __SCHEMA__.rystem_delivery_refresh($1, $2);
                        RETURN;
                    END IF;
                END IF;
                IF unit.kind = 3 THEN
                    -- Still reserved, from an address that may still send, for a domain that is still ready.
                    IF EXISTS (SELECT 1 FROM __SCHEMA__.email_transport_policies p WHERE p.tenant_id = $1 AND p.direct_paused)
                        OR NOT __SCHEMA__.rystem_direct_domain_ready($1, item.domain_id) THEN RETURN; END IF;
                    UPDATE __SCHEMA__.email_direct_attempts x SET handed_off_at = clock_timestamp(),
                            expires_at = clock_timestamp() + interval '10 minutes'
                        WHERE x.lease_id = $4 AND x.tenant_id = $1 AND x.released_at IS NULL
                            AND x.expires_at > clock_timestamp()
                            AND __SCHEMA__.rystem_direct_address_usable(x.address_id, x.node);
                    IF NOT FOUND THEN RETURN; END IF;
                END IF;
                IF unit.lease_until <= clock_timestamp() THEN RETURN; END IF;
                token := COALESCE(unit.return_path_token, gen_random_uuid());
                UPDATE __SCHEMA__.email_outbox_deliveries d SET state = 'handing_off',
                        lease_until = clock_timestamp() + interval '7 minutes', return_path_token = token
                    WHERE d.tenant_id = $1 AND d.message_id = $2 AND d.id = $3;
                PERFORM __SCHEMA__.rystem_delivery_refresh($1, $2);
                RETURN QUERY SELECT token, ARRAY(SELECT r.ordinal FROM __SCHEMA__.email_outbox_recipients r
                    WHERE r.tenant_id = $1 AND r.message_id = $2 AND r.delivery_id = $3 AND r.state IN ('pending', 'deferred')
                    ORDER BY r.ordinal);
            END
            $function$;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_heartbeat(text, text[], integer[]) RETURNS void
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $function$
            INSERT INTO __SCHEMA__.email_delivery_nodes(name, local_addresses, kinds) VALUES ($1, $2, $3)
                ON CONFLICT (name) DO UPDATE SET local_addresses = $2, kinds = $3, seen_at = clock_timestamp();
            DELETE FROM __SCHEMA__.email_delivery_nodes n WHERE n.seen_at < clock_timestamp() - interval '7 days';
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_delivery_heartbeat(text, text[], integer[]) FROM PUBLIC;

        -- delivery host, its local addresses. The checks that are due: at once after a change or a request, every
        -- twelve hours while they pass, every hour while they do not.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_preflight_claim(text, text[])
            RETURNS TABLE (address_id uuid, address_revision bigint, checks_revision bigint, public_address text,
                local_address text, ehlo_name text, static_confirmed boolean, bounce_host text, spf_include text,
                return_path_label text, probe_domains text[], blocklists text[], tenant_id uuid, domain_id uuid,
                domain_name text)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            #variable_conflict use_column
            DECLARE settings __SCHEMA__.email_direct_settings%ROWTYPE; chosen record; known record; sample record;
                instant timestamptz := clock_timestamp();
            BEGIN
                SELECT * INTO settings FROM __SCHEMA__.email_direct_settings s;
                SELECT d.tenant_id, d.id, d.name::text AS name INTO sample FROM __SCHEMA__.email_dkim_keys k
                    JOIN __SCHEMA__.email_domains d ON d.tenant_id = k.tenant_id AND d.id = k.domain_id
                    JOIN __SCHEMA__.tenants t ON t.id = d.tenant_id
                    WHERE t.active AND __SCHEMA__.rystem_direct_dkim_current(d.tenant_id, d.id)
                    ORDER BY d.tenant_id, d.id LIMIT 1;
                FOR chosen IN SELECT a.* FROM __SCHEMA__.email_direct_addresses a
                    WHERE a.enabled AND a.local_address = ANY($2) ORDER BY a.id
                LOOP
                    INSERT INTO __SCHEMA__.email_delivery_preflights(node, address_id) VALUES ($1, chosen.id)
                        ON CONFLICT DO NOTHING;
                    SELECT * INTO known FROM __SCHEMA__.email_delivery_preflights p
                        WHERE p.node = $1 AND p.address_id = chosen.id FOR UPDATE SKIP LOCKED;
                    CONTINUE WHEN NOT FOUND;
                    IF known.address_revision IS NOT DISTINCT FROM chosen.checks_revision
                        AND known.checks_revision IS NOT DISTINCT FROM settings.checks_revision THEN
                        -- Being checked now.
                        CONTINUE WHEN known.claimed_at > instant - interval '5 minutes'
                            AND (known.checked_at IS NULL OR known.checked_at < known.claimed_at);
                        CONTINUE WHEN known.checked_at >= known.claimed_at
                            AND (settings.preflight_requested_at IS NULL OR settings.preflight_requested_at <= known.claimed_at)
                            AND known.checked_at > instant - CASE WHEN known.passed THEN interval '12 hours' ELSE interval '1 hour' END;
                    END IF;
                    UPDATE __SCHEMA__.email_delivery_preflights p SET claimed_at = instant,
                            passed = p.passed AND p.address_revision IS NOT DISTINCT FROM chosen.checks_revision
                                AND p.checks_revision IS NOT DISTINCT FROM settings.checks_revision,
                            address_revision = chosen.checks_revision, checks_revision = settings.checks_revision
                        WHERE p.node = $1 AND p.address_id = chosen.id;
                    RETURN QUERY SELECT chosen.id, chosen.checks_revision, settings.checks_revision, chosen.public_address,
                        chosen.local_address, chosen.ehlo_name, chosen.static_confirmed, settings.bounce_host,
                        settings.spf_include, settings.return_path_label, settings.probe_domains, settings.blocklists,
                        sample.tenant_id, sample.id, sample.name;
                END LOOP;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_delivery_preflight_claim(text, text[]) FROM PUBLIC;

        -- delivery host, address, address revision, settings revision, one object for each check. The address passes
        -- only with all seven checks passed (002-FR-047).
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_delivery_preflight_complete(text, uuid, bigint, bigint, jsonb)
            RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF $5 IS NULL OR jsonb_typeof($5) <> 'array' OR jsonb_array_length($5) > 20 THEN RETURN false; END IF;
                UPDATE __SCHEMA__.email_delivery_preflights p SET checked_at = clock_timestamp(), checks = $5,
                    passed = NOT EXISTS (SELECT 1 FROM jsonb_array_elements($5) c WHERE c->>'outcome' IS DISTINCT FROM 'passed')
                        AND (SELECT count(DISTINCT c->>'check') FROM jsonb_array_elements($5) c
                            WHERE c->>'check' IN ('0', '1', '2', '3', '4', '5', '6')) = 7
                FROM __SCHEMA__.email_direct_addresses a, __SCHEMA__.email_direct_settings s
                WHERE p.node = $1 AND p.address_id = $2 AND a.id = $2 AND a.checks_revision = $3 AND s.checks_revision = $4
                    AND p.address_revision = $3 AND p.checks_revision = $4;
                RETURN FOUND;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_delivery_preflight_complete(text, uuid, bigint, bigint, jsonb) FROM PUBLIC;

        -- The DNS refresh worker checks the sender domains of organizations allowed to send directly: every minute
        -- while something is missing, every six hours once ready, at once after the platform values change.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_dns_readiness_claim()
            RETURNS TABLE (tenant_id uuid, domain_id uuid, domain_name text, lease_id uuid, bounce_host text,
                spf_include text, return_path_label text)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            #variable_conflict use_column
            DECLARE settings __SCHEMA__.email_direct_settings%ROWTYPE; chosen record; claim uuid := gen_random_uuid();
            BEGIN
                SELECT * INTO settings FROM __SCHEMA__.email_direct_settings s;
                IF settings.bounce_host IS NULL OR settings.spf_include IS NULL THEN RETURN; END IF;
                SELECT d.tenant_id, d.id, d.name::text AS name INTO chosen FROM __SCHEMA__.email_domains d
                    JOIN __SCHEMA__.tenants t ON t.id = d.tenant_id AND t.active
                    JOIN __SCHEMA__.email_transport_policies p ON p.tenant_id = d.tenant_id AND p.allow_direct
                    LEFT JOIN __SCHEMA__.email_sender_readiness r ON r.tenant_id = d.tenant_id AND r.domain_id = d.id
                    WHERE d.claimed AND d.enabled AND NOT d.retired AND d.verified_until > clock_timestamp()
                        AND (r.tenant_id IS NULL OR (r.lease_until IS NULL OR r.lease_until <= clock_timestamp())
                            AND (r.next_check_at <= clock_timestamp() OR r.checks_revision IS DISTINCT FROM settings.checks_revision))
                    ORDER BY r.next_check_at NULLS FIRST, d.tenant_id, d.id LIMIT 1;
                IF NOT FOUND THEN RETURN; END IF;
                -- The organization first, as the portal does; the row written below refers to the domain.
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = chosen.tenant_id FOR KEY SHARE SKIP LOCKED;
                IF NOT FOUND THEN RETURN; END IF;
                INSERT INTO __SCHEMA__.email_sender_readiness AS r (tenant_id, domain_id, checks_revision, lease_id, lease_until)
                    VALUES (chosen.tenant_id, chosen.id, settings.checks_revision, claim, clock_timestamp() + interval '2 minutes')
                    ON CONFLICT (tenant_id, domain_id) DO UPDATE SET lease_id = claim,
                        lease_until = clock_timestamp() + interval '2 minutes',
                        checked_at = CASE WHEN r.checks_revision IS NOT DISTINCT FROM settings.checks_revision THEN r.checked_at END,
                        checks_revision = settings.checks_revision
                    WHERE r.lease_until IS NULL OR r.lease_until <= clock_timestamp();
                IF NOT FOUND THEN RETURN; END IF;
                RETURN QUERY SELECT chosen.tenant_id, chosen.id, chosen.name, claim, settings.bounce_host,
                    settings.spf_include, settings.return_path_label;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_dns_readiness_claim() FROM PUBLIC;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_dns_readiness_complete(uuid, uuid, uuid, text[])
            RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF $4 IS NULL OR NOT $4 <@ ARRAY['return_mx', 'spf', 'dmarc', 'dkim'] THEN RETURN false; END IF;
                -- The organization first, as the portal does.
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 FOR KEY SHARE;
                UPDATE __SCHEMA__.email_sender_readiness r SET missing = array_remove($4, 'dkim'), checked_at = clock_timestamp(),
                    lease_id = NULL, lease_until = NULL, next_check_at = clock_timestamp()
                        + CASE WHEN cardinality($4) = 0 THEN interval '6 hours' ELSE interval '1 minute' END
                WHERE r.tenant_id = $1 AND r.domain_id = $2 AND r.lease_id = $3 AND r.lease_until > clock_timestamp();
                RETURN FOUND;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_dns_readiness_complete(uuid, uuid, uuid, text[]) FROM PUBLIC;

        -- The platform values the organization's return-path records point at.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_transport_direct_dns(uuid, uuid, bigint)
            RETURNS TABLE (bounce_host text, spf_include text, return_path_label text)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT s.bounce_host, s.spf_include, s.return_path_label FROM __SCHEMA__.email_direct_settings s
            WHERE __SCHEMA__.rystem_transport_admin($1, $2, $3)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_transport_direct_dns(uuid, uuid, bigint) FROM PUBLIC;

        -- One row without a domain: the caller may not read.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_transport_readiness(uuid, uuid, bigint)
            RETURNS TABLE (domain_id uuid, domain_name text, ready boolean, missing text[], checked_at timestamptz)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT NULL::uuid, NULL::text, false, NULL::text[], NULL::timestamptz
                WHERE NOT __SCHEMA__.rystem_transport_admin($1, $2, $3)
            UNION ALL
            (SELECT d.id, d.name::text, __SCHEMA__.rystem_direct_domain_ready($1, d.id),
                COALESCE(r.missing, '{}') || CASE WHEN __SCHEMA__.rystem_direct_dkim_current($1, d.id)
                    THEN '{}'::text[] ELSE '{dkim}'::text[] END, r.checked_at
            FROM __SCHEMA__.email_domains d
            LEFT JOIN LATERAL (SELECT x.missing, x.checked_at FROM __SCHEMA__.email_sender_readiness x
                JOIN __SCHEMA__.email_direct_settings s ON s.checks_revision = x.checks_revision
                WHERE x.tenant_id = d.tenant_id AND x.domain_id = d.id AND x.checked_at IS NOT NULL) r ON true
            WHERE d.tenant_id = $1 AND d.claimed AND NOT d.retired AND __SCHEMA__.rystem_transport_admin($1, $2, $3)
            ORDER BY d.name)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_transport_readiness(uuid, uuid, bigint) FROM PUBLIC;

        -- A check the administrator asked for now.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_transport_readiness_save(uuid, uuid, bigint, uuid, text[])
            RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF NOT __SCHEMA__.rystem_transport_admin($1, $2, $3) OR $5 IS NULL
                    OR NOT $5 <@ ARRAY['return_mx', 'spf', 'dmarc', 'dkim'] THEN RETURN false; END IF;
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 FOR KEY SHARE;
                INSERT INTO __SCHEMA__.email_sender_readiness(tenant_id, domain_id, missing, checked_at, checks_revision, next_check_at)
                    SELECT d.tenant_id, d.id, array_remove($5, 'dkim'), clock_timestamp(), s.checks_revision,
                        clock_timestamp() + CASE WHEN cardinality($5) = 0 THEN interval '6 hours' ELSE interval '1 minute' END
                    FROM __SCHEMA__.email_domains d, __SCHEMA__.email_direct_settings s
                    WHERE d.tenant_id = $1 AND d.id = $4 AND d.claimed AND NOT d.retired
                    ON CONFLICT (tenant_id, domain_id) DO UPDATE SET missing = excluded.missing,
                        checked_at = excluded.checked_at, checks_revision = excluded.checks_revision,
                        next_check_at = excluded.next_check_at, lease_id = NULL, lease_until = NULL;
                RETURN FOUND;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_transport_readiness_save(uuid, uuid, bigint, uuid, text[]) FROM PUBLIC;

        -- Platform administration of direct delivery. Every function checks the platform administrator again.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_direct_read(uuid, uuid, bigint) RETURNS jsonb
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT jsonb_build_object('enabled', s.enabled, 'bounceHost', s.bounce_host, 'spfInclude', s.spf_include,
                    'returnPathLabel', s.return_path_label, 'probeDomains', s.probe_domains, 'blocklists', s.blocklists,
                    'limits', jsonb_build_object('destinationSessions', s.destination_sessions,
                        'destinationPerMinute', s.destination_per_minute, 'addressSessions', s.address_sessions,
                        'tenantConcurrent', s.tenant_concurrent, 'tenantPerMinute', s.tenant_per_minute),
                    'warmupCaps', s.warmup_caps, 'revision', s.revision,
                    'preflightRequestedAt', s.preflight_requested_at,
                    'addresses', (SELECT COALESCE(jsonb_agg(jsonb_build_object('id', a.id, 'publicAddress', a.public_address,
                            'localAddress', a.local_address, 'ehloName', a.ehlo_name, 'enabled', a.enabled,
                            'paused', a.paused, 'staticConfirmed', a.static_confirmed, 'revision', a.revision,
                            'warmupStartedOn', a.warmup_started_on,
                            'warmupDay', (clock_timestamp() AT TIME ZONE 'utc')::date - a.warmup_started_on + 1,
                            'sentToday', (SELECT count(*) FROM __SCHEMA__.email_direct_attempts x WHERE x.address_id = a.id
                                AND x.handed_off_at >= date_trunc('day', clock_timestamp() AT TIME ZONE 'utc') AT TIME ZONE 'utc'),
                            'usable', EXISTS (SELECT 1 FROM __SCHEMA__.email_delivery_preflights p
                                WHERE p.address_id = a.id AND __SCHEMA__.rystem_direct_address_usable(a.id, p.node)),
                            'checks', (SELECT COALESCE(jsonb_agg(jsonb_build_object('node', p.node, 'checkedAt', p.checked_at,
                                    'passed', p.passed, 'results', p.checks,
                                    'current', COALESCE(p.address_revision = a.checks_revision
                                        AND p.checks_revision = s.checks_revision
                                        AND p.checked_at > clock_timestamp() - interval '24 hours', false))
                                    ORDER BY p.node), '[]'::jsonb)
                                FROM __SCHEMA__.email_delivery_preflights p
                                WHERE p.address_id = a.id AND p.checked_at IS NOT NULL))
                            ORDER BY a.created_at, a.id), '[]'::jsonb) FROM __SCHEMA__.email_direct_addresses a),
                    'nodes', (SELECT COALESCE(jsonb_agg(jsonb_build_object('name', n.name,
                            'localAddresses', n.local_addresses, 'kinds', n.kinds, 'seenAt', n.seen_at)
                            ORDER BY n.name), '[]'::jsonb)
                        FROM __SCHEMA__.email_delivery_nodes n WHERE n.seen_at > clock_timestamp() - interval '1 day'))
            FROM __SCHEMA__.email_direct_settings s WHERE __SCHEMA__.rystem_platform_admin($1, $2, $3)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_platform_direct_read(uuid, uuid, bigint) FROM PUBLIC;

        -- tenant, actor, version, expected, bounce host, SPF include, label, probe domains, blocklists, the five
        -- limits, warm-up caps. 0 saved, 1 forbidden, 2 conflict, 5 invalid.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_direct_settings_save(uuid, uuid, bigint, bigint, text, text,
            text, text[], text[], integer, integer, integer, integer, integer, integer[]) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE saved __SCHEMA__.email_direct_settings%ROWTYPE;
            BEGIN
                IF NOT __SCHEMA__.rystem_platform_admin($1, $2, $3) THEN RETURN 1; END IF;
                IF $4 IS NULL OR $7 IS NULL OR $8 IS NULL OR $9 IS NULL OR $15 IS NULL
                    OR array_position($8, NULL) IS NOT NULL OR array_position($9, NULL) IS NOT NULL
                    OR array_position($15, NULL) IS NOT NULL THEN RETURN 5; END IF;
                SELECT * INTO saved FROM __SCHEMA__.email_direct_settings s FOR UPDATE;
                IF saved.revision <> $4 THEN RETURN 2; END IF;
                UPDATE __SCHEMA__.email_direct_settings s SET bounce_host = $5, spf_include = $6, return_path_label = $7,
                    probe_domains = $8, blocklists = $9, destination_sessions = $10, destination_per_minute = $11,
                    address_sessions = $12, tenant_concurrent = $13, tenant_per_minute = $14, warmup_caps = $15,
                    revision = s.revision + 1,
                    -- A change of what the checks look at makes earlier results worthless.
                    checks_revision = s.checks_revision + CASE WHEN (s.bounce_host, s.spf_include, s.return_path_label,
                        s.probe_domains, s.blocklists) IS DISTINCT FROM ($5, $6, $7, $8, $9) THEN 1 ELSE 0 END;
                INSERT INTO __SCHEMA__.email_transport_audit (actor_tenant_id, actor_administrator_id, action)
                    VALUES ($1, $2, 'direct.settings_saved');
                RETURN 0;
            EXCEPTION WHEN check_violation OR not_null_violation THEN
                RETURN 5;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_platform_direct_settings_save(uuid, uuid, bigint, bigint, text, text, text, text[], text[], integer, integer, integer, integer, integer, integer[]) FROM PUBLIC;

        -- tenant, actor, version, expected, enabled. 9: a sending address must have passed its checks first.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_direct_enable(uuid, uuid, bigint, bigint, boolean)
            RETURNS integer LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE saved __SCHEMA__.email_direct_settings%ROWTYPE;
            BEGIN
                IF NOT __SCHEMA__.rystem_platform_admin($1, $2, $3) THEN RETURN 1; END IF;
                IF $4 IS NULL OR $5 IS NULL THEN RETURN 5; END IF;
                SELECT * INTO saved FROM __SCHEMA__.email_direct_settings s FOR UPDATE;
                IF saved.revision <> $4 THEN RETURN 2; END IF;
                IF $5 AND (saved.bounce_host IS NULL OR saved.spf_include IS NULL
                    OR NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_delivery_preflights p
                        WHERE __SCHEMA__.rystem_direct_address_usable(p.address_id, p.node))) THEN RETURN 9; END IF;
                UPDATE __SCHEMA__.email_direct_settings s SET enabled = $5, revision = s.revision + 1;
                INSERT INTO __SCHEMA__.email_transport_audit (actor_tenant_id, actor_administrator_id, action)
                    VALUES ($1, $2, CASE WHEN $5 THEN 'direct.enabled' ELSE 'direct.disabled' END);
                RETURN 0;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_platform_direct_enable(uuid, uuid, bigint, bigint, boolean) FROM PUBLIC;

        -- tenant, actor, version, address (null: new), public, local, EHLO name, enabled, paused, static confirmed,
        -- warm-up, expected revision. 0 saved, 1 forbidden, 2 conflict, 5 invalid, 7 no such address.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_direct_address_save(uuid, uuid, bigint, uuid, text, text,
            text, boolean, boolean, boolean, boolean, bigint) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE saved __SCHEMA__.email_direct_addresses%ROWTYPE; today date := (clock_timestamp() AT TIME ZONE 'utc')::date;
            BEGIN
                IF NOT __SCHEMA__.rystem_platform_admin($1, $2, $3) THEN RETURN 1; END IF;
                IF $5 IS NULL OR $6 IS NULL OR $7 IS NULL OR $8 IS NULL OR $9 IS NULL OR $10 IS NULL OR $11 IS NULL
                    THEN RETURN 5; END IF;
                -- One writer at a time, so that the bound below holds.
                PERFORM 1 FROM __SCHEMA__.email_direct_settings s FOR UPDATE;
                IF $4 IS NULL THEN
                    IF (SELECT count(*) FROM __SCHEMA__.email_direct_addresses) >= 50 THEN RETURN 5; END IF;
                    INSERT INTO __SCHEMA__.email_direct_addresses(public_address, local_address, ehlo_name, enabled, paused,
                            static_confirmed, warmup_started_on)
                        VALUES ($5, $6, $7, $8, $9, $10, CASE WHEN $11 THEN today END);
                ELSE
                    SELECT * INTO saved FROM __SCHEMA__.email_direct_addresses a WHERE a.id = $4 FOR UPDATE;
                    IF NOT FOUND THEN RETURN 7; END IF;
                    IF saved.revision IS DISTINCT FROM $12 THEN RETURN 2; END IF;
                    UPDATE __SCHEMA__.email_direct_addresses a SET public_address = $5, local_address = $6, ehlo_name = $7,
                        enabled = $8, paused = $9, static_confirmed = $10,
                        warmup_started_on = CASE WHEN $11 THEN COALESCE(a.warmup_started_on, today) END,
                        revision = a.revision + 1,
                        checks_revision = a.checks_revision + CASE WHEN (a.public_address, a.local_address, a.ehlo_name,
                            a.static_confirmed) IS DISTINCT FROM ($5, $6, $7, $10) THEN 1 ELSE 0 END
                    WHERE a.id = $4;
                END IF;
                INSERT INTO __SCHEMA__.email_transport_audit (actor_tenant_id, actor_administrator_id, action)
                    VALUES ($1, $2, 'direct.address_saved');
                RETURN 0;
            EXCEPTION WHEN unique_violation THEN
                RETURN 5;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_platform_direct_address_save(uuid, uuid, bigint, uuid, text, text, text, boolean, boolean, boolean, boolean, bigint) FROM PUBLIC;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_direct_preflight_request(uuid, uuid, bigint) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF NOT __SCHEMA__.rystem_platform_admin($1, $2, $3) THEN RETURN 1; END IF;
                UPDATE __SCHEMA__.email_direct_settings s SET preflight_requested_at = clock_timestamp();
                INSERT INTO __SCHEMA__.email_transport_audit (actor_tenant_id, actor_administrator_id, action)
                    VALUES ($1, $2, 'direct.preflight_requested');
                RETURN 0;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_platform_direct_preflight_request(uuid, uuid, bigint) FROM PUBLIC;

        -- tenant, actor, version, organization, paused (null: read). status: 0, 1 forbidden, 7 no such organization.
        -- Queued direct mail of a paused organization waits.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_platform_direct_pause(uuid, uuid, bigint, uuid, boolean)
            RETURNS TABLE (status integer, paused boolean)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            #variable_conflict use_column
            BEGIN
                IF NOT __SCHEMA__.rystem_platform_admin($1, $2, $3) THEN RETURN QUERY SELECT 1, false; RETURN; END IF;
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $4 FOR UPDATE;
                IF NOT FOUND THEN RETURN QUERY SELECT 7, false; RETURN; END IF;
                IF $5 IS NOT NULL THEN
                    INSERT INTO __SCHEMA__.email_transport_policies (tenant_id, direct_paused, revision) VALUES ($4, $5, 1)
                        ON CONFLICT (tenant_id) DO UPDATE SET direct_paused = $5;
                    INSERT INTO __SCHEMA__.email_transport_audit (tenant_id, actor_tenant_id, actor_administrator_id, action)
                        VALUES ($4, $1, $2, CASE WHEN $5 THEN 'direct.paused' ELSE 'direct.resumed' END);
                END IF;
                RETURN QUERY SELECT 0, COALESCE((SELECT p.direct_paused FROM __SCHEMA__.email_transport_policies p
                    WHERE p.tenant_id = $4), false);
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_platform_direct_pause(uuid, uuid, bigint, uuid, boolean) FROM PUBLIC;

        -- As at schema 56, with how each unit was encrypted (direct delivery only).
        -- tenant, actor, version, message, state, sender, from, to, after, limit. Newest first, never a body.
        -- With a message, only that one. After a cursor, only older ones; subject and addresses only while retained.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_admin_message_list(uuid, uuid, bigint, uuid, text, uuid,
            timestamptz, timestamptz, uuid, integer)
            RETURNS TABLE (message_id uuid, created_at timestamptz, completed_at timestamptz, origin text, state text,
                failure_code text, sender_id uuid, sender_address text, subject text, retained boolean,
                recipients jsonb, deliveries jsonb)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT e.id, e.created_at, e.completed_at, e.origin,
                CASE e.state WHEN 'leased' THEN 'sending' WHEN 'handing_off' THEN 'sending'
                    WHEN 'sent' THEN 'accepted_by_transport' ELSE e.state END,
                e.failure_code, e.sender_id, e.sender_address::text, e.subject::text, e.payload_purged_at IS NULL,
                (SELECT COALESCE(jsonb_agg(jsonb_build_object(
                        'address', e.recipients[r.ordinal],
                        'kind', CASE WHEN e.to_count IS NULL OR r.ordinal <= e.to_count THEN 'to'
                            WHEN r.ordinal <= e.to_count + COALESCE(e.cc_count, 0) THEN 'cc' ELSE 'bcc' END,
                        'state', r.state, 'replyCode', r.reply_code, 'enhancedStatus', r.enhanced_status,
                        'updatedAt', r.updated_at,
                        'bounce', CASE b.kind WHEN 2 THEN 'bounced' WHEN 1 THEN 'delayed' END,
                        'tls', (SELECT u.tls FROM __SCHEMA__.email_outbox_deliveries u WHERE u.tenant_id = r.tenant_id
                            AND u.message_id = r.message_id AND u.id = r.delivery_id))
                        ORDER BY r.ordinal), '[]'::jsonb)
                    FROM __SCHEMA__.email_outbox_recipients r
                    LEFT JOIN __SCHEMA__.email_recipient_bounces b ON b.tenant_id = r.tenant_id
                        AND b.message_id = r.message_id AND b.recipient_index = r.ordinal
                    WHERE r.tenant_id = e.tenant_id AND r.message_id = e.id),
                (SELECT COALESCE(jsonb_agg(jsonb_build_object(
                        'transport', CASE d.kind WHEN 1 THEN 'platform_relay' WHEN 2 THEN 'tenant_relay' ELSE 'direct' END,
                        'state', d.state, 'attempts', d.attempts,
                        'nextAttemptAt', CASE WHEN d.state = 'pending' THEN d.next_attempt_at END,
                        'expiresAt', d.expires_at, 'reason', d.reason, 'replyCode', d.reply_code,
                        'enhancedStatus', d.enhanced_status, 'completedAt', d.completed_at, 'tls', d.tls)
                        ORDER BY d.id), '[]'::jsonb)
                    FROM __SCHEMA__.email_outbox_deliveries d
                    WHERE d.tenant_id = e.tenant_id AND d.message_id = e.id)
            FROM __SCHEMA__.email_outbox e
            WHERE e.tenant_id = $1 AND __SCHEMA__.rystem_transport_admin($1, $2, $3)
                AND ($4 IS NULL OR e.id = $4)
                AND ($5 IS NULL OR e.state = ANY(CASE $5 WHEN 'sending' THEN ARRAY['leased', 'handing_off']
                    WHEN 'accepted_by_transport' THEN ARRAY['sent'] ELSE ARRAY[$5] END))
                AND ($6 IS NULL OR e.sender_id = $6)
                AND ($7 IS NULL OR e.created_at >= $7)
                AND ($8 IS NULL OR e.created_at < $8)
                AND ($9 IS NULL OR (e.created_at, e.id) < (SELECT c.created_at, c.id FROM __SCHEMA__.email_outbox c
                    WHERE c.tenant_id = $1 AND c.id = $9))
            ORDER BY e.created_at DESC, e.id DESC
            LIMIT least(greatest($10, 1), 101)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_admin_message_list(uuid, uuid, bigint, uuid, text, uuid, timestamptz, timestamptz, uuid, integer) FROM PUBLIC;
        """;
}
