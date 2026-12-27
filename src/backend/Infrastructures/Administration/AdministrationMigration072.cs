namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration072
{
    internal const string Sql = """
        -- Services inside an organization (014): named areas, each with its own domains, senders, keys and usage.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.organization_services (
            tenant_id uuid NOT NULL REFERENCES __SCHEMA__.tenants(id) ON DELETE CASCADE,
            id uuid NOT NULL DEFAULT gen_random_uuid() CHECK (id <> '00000000-0000-0000-0000-000000000000'),
            name text NOT NULL CHECK (char_length(name) BETWEEN 1 AND 80 AND name = btrim(name) AND name !~ '[[:cntrl:]]'),
            -- The first service: every organization has one, and it is never archived.
            is_default boolean NOT NULL DEFAULT false,
            archived_at timestamptz,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            version bigint NOT NULL DEFAULT 0 CHECK (version >= 0),
            PRIMARY KEY (tenant_id, id),
            CHECK (NOT is_default OR archived_at IS NULL)
        );
        CREATE UNIQUE INDEX IF NOT EXISTS organization_services_default
            ON __SCHEMA__.organization_services(tenant_id) WHERE is_default;
        CREATE UNIQUE INDEX IF NOT EXISTS organization_services_name
            ON __SCHEMA__.organization_services(tenant_id, lower(name)) WHERE archived_at IS NULL;
        REVOKE ALL ON __SCHEMA__.organization_services FROM PUBLIC;
        ALTER TABLE __SCHEMA__.organization_services ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.organization_services;
        CREATE POLICY tenant_scope ON __SCHEMA__.organization_services
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);

        -- Who added, renamed, archived or restored which service.
        ALTER TABLE __SCHEMA__.organization_audit ADD COLUMN IF NOT EXISTS service_id uuid;
        ALTER TABLE __SCHEMA__.organization_audit DROP CONSTRAINT IF EXISTS organization_audit_action_check,
            ADD CONSTRAINT organization_audit_action_check CHECK (action IN ('organization.created',
                'organization.renamed', 'organization.suspended', 'organization.reactivated', 'service.created',
                'service.renamed', 'service.archived', 'service.restored'));

        -- The first service is named after the organization.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_service_first_name(text) RETURNS text
            LANGUAGE sql IMMUTABLE SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT COALESCE(NULLIF(rtrim(left(btrim(regexp_replace($1, '[[:cntrl:]]', '', 'g')), 80)), ''), 'Main')
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_service_first_name(text) FROM PUBLIC;
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_service_first() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                INSERT INTO __SCHEMA__.organization_services(tenant_id, name, is_default)
                    VALUES (NEW.id, __SCHEMA__.rystem_service_first_name(NEW.name), true);
                RETURN NULL;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_service_first() FROM PUBLIC;
        DROP TRIGGER IF EXISTS tenants_first_service ON __SCHEMA__.tenants;
        CREATE TRIGGER tenants_first_service AFTER INSERT ON __SCHEMA__.tenants
            FOR EACH ROW EXECUTE FUNCTION __SCHEMA__.rystem_service_first();
        INSERT INTO __SCHEMA__.organization_services(tenant_id, name, is_default)
            SELECT t.id, __SCHEMA__.rystem_service_first_name(t.name), true FROM __SCHEMA__.tenants t
            WHERE NOT EXISTS (SELECT 1 FROM __SCHEMA__.organization_services s WHERE s.tenant_id = t.id AND s.is_default);

        -- Everything that existed belongs to the first service. No trigger of the tables fires meanwhile: an upgrade
        -- changes nothing else, not the authorization epoch of a domain nor what queued mail was accepted against.
        DO $block$
        DECLARE name text;
        BEGIN
            FOREACH name IN ARRAY ARRAY['email_domains', 'email_senders', 'email_sender_groups',
                'email_sender_group_members', 'email_api_keys', 'email_api_key_grants', 'email_templates',
                'email_template_senders', 'email_template_keys', 'email_outbox', 'marketplace_usage', 'mail_mailboxes',
                'mail_aliases', 'mail_alias_targets', 'mail_addresses', 'mail_inbound_domains']
            LOOP
                EXECUTE format('ALTER TABLE __SCHEMA__.%I ADD COLUMN IF NOT EXISTS service_id uuid', name);
                EXECUTE format('ALTER TABLE __SCHEMA__.%I DISABLE TRIGGER USER', name);
                EXECUTE format('UPDATE __SCHEMA__.%I x SET service_id = s.id FROM __SCHEMA__.organization_services s '
                    'WHERE s.tenant_id = x.tenant_id AND s.is_default AND x.service_id IS NULL', name);
                EXECUTE format('ALTER TABLE __SCHEMA__.%I ENABLE TRIGGER USER', name);
                EXECUTE format('ALTER TABLE __SCHEMA__.%I ALTER COLUMN service_id SET NOT NULL', name);
            END LOOP;
        END
        $block$;

        -- What stands on its own takes the writer's service, or the first one.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_service_default() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF NEW.service_id IS NULL THEN
                    SELECT s.id INTO NEW.service_id FROM __SCHEMA__.organization_services s
                        WHERE s.tenant_id = NEW.tenant_id AND s.is_default;
                END IF;
                RETURN NEW;
            END
            $function$;
        -- What hangs from something else takes its service, whatever the writer says. A missing parent is left to its
        -- foreign key to refuse.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_service_inherit() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE parent uuid;
            BEGIN
                EXECUTE format('SELECT p.service_id FROM %I.%I p WHERE p.tenant_id = $1 AND p.id = $2',
                        TG_TABLE_SCHEMA, TG_ARGV[0])
                    INTO parent USING NEW.tenant_id, (to_jsonb(NEW) ->> TG_ARGV[1])::uuid;
                NEW.service_id := COALESCE(parent, (SELECT s.id FROM __SCHEMA__.organization_services s
                    WHERE s.tenant_id = NEW.tenant_id AND s.is_default));
                RETURN NEW;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_service_default(), __SCHEMA__.rystem_service_inherit() FROM PUBLIC;
        DO $block$
        DECLARE name text; link text[];
        BEGIN
            FOREACH name IN ARRAY ARRAY['email_domains', 'email_sender_groups', 'email_api_keys', 'email_templates',
                'mail_mailboxes', 'mail_aliases', 'marketplace_usage']
            LOOP
                EXECUTE format('DROP TRIGGER IF EXISTS %I ON __SCHEMA__.%I', name || '_service', name);
                EXECUTE format('CREATE TRIGGER %I BEFORE INSERT ON __SCHEMA__.%I FOR EACH ROW '
                    'EXECUTE FUNCTION __SCHEMA__.rystem_service_default()', name || '_service', name);
            END LOOP;
            -- table, parent, the column that names it
            FOREACH link SLICE 1 IN ARRAY ARRAY[
                ['email_senders', 'email_domains', 'domain_id'],
                ['email_sender_group_members', 'email_sender_groups', 'group_id'],
                ['email_api_key_grants', 'email_api_keys', 'key_id'],
                ['email_template_senders', 'email_templates', 'template_id'],
                ['email_template_keys', 'email_templates', 'template_id'],
                ['email_outbox', 'email_senders', 'sender_id'],
                ['mail_addresses', 'email_domains', 'domain_id'],
                ['mail_alias_targets', 'mail_aliases', 'alias_id'],
                ['mail_inbound_domains', 'email_domains', 'domain_id']]
            LOOP
                EXECUTE format('DROP TRIGGER IF EXISTS %I ON __SCHEMA__.%I', link[1] || '_service', link[1]);
                EXECUTE format('CREATE TRIGGER %I BEFORE INSERT ON __SCHEMA__.%I FOR EACH ROW '
                    'EXECUTE FUNCTION __SCHEMA__.rystem_service_inherit(%L, %L)', link[1] || '_service', link[1],
                    link[2], link[3]);
            END LOOP;
        END
        $block$;

        -- Names are each service's own.
        ALTER TABLE __SCHEMA__.email_sender_groups DROP CONSTRAINT IF EXISTS email_sender_groups_tenant_id_name_key;
        CREATE UNIQUE INDEX IF NOT EXISTS email_sender_groups_name
            ON __SCHEMA__.email_sender_groups(tenant_id, service_id, name);
        DROP INDEX IF EXISTS __SCHEMA__.email_templates_live_name;
        CREATE UNIQUE INDEX IF NOT EXISTS email_templates_service_name
            ON __SCHEMA__.email_templates(tenant_id, service_id, name) WHERE NOT archived;

        -- A service is chosen once. Nothing moves to another.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_service_fixed() RETURNS trigger
            LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                RAISE EXCEPTION 'The service of a row does not change.' USING ERRCODE = 'check_violation';
            END
            $function$;
        -- An archived service takes nothing new, no new mail either. The lock lets archiving and acceptance follow one
        -- another, whoever writes.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_service_open() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE archived timestamptz;
            BEGIN
                SELECT s.archived_at INTO archived FROM __SCHEMA__.organization_services s
                    WHERE s.tenant_id = NEW.tenant_id AND s.id = NEW.service_id FOR SHARE;
                IF archived IS NOT NULL THEN
                    RAISE EXCEPTION 'The service is archived.' USING ERRCODE = 'RY410';
                END IF;
                RETURN NEW;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_service_fixed(), __SCHEMA__.rystem_service_open() FROM PUBLIC;
        DO $block$
        DECLARE name text;
        BEGIN
            FOREACH name IN ARRAY ARRAY['email_domains', 'email_senders', 'email_sender_groups',
                'email_sender_group_members', 'email_api_keys', 'email_api_key_grants', 'email_templates',
                'email_template_senders', 'email_template_keys', 'email_outbox', 'marketplace_usage', 'mail_mailboxes',
                'mail_aliases', 'mail_alias_targets', 'mail_addresses', 'mail_inbound_domains']
            LOOP
                EXECUTE format('DROP TRIGGER IF EXISTS %I ON __SCHEMA__.%I', name || '_service_fixed', name);
                EXECUTE format('CREATE TRIGGER %I BEFORE UPDATE ON __SCHEMA__.%I FOR EACH ROW '
                    'WHEN (OLD.service_id IS DISTINCT FROM NEW.service_id) '
                    'EXECUTE FUNCTION __SCHEMA__.rystem_service_fixed()', name || '_service_fixed', name);
            END LOOP;
            -- Named to run after the trigger that fills the service in.
            FOREACH name IN ARRAY ARRAY['email_domains', 'email_senders', 'email_sender_groups', 'email_api_keys',
                'email_templates', 'email_outbox', 'mail_mailboxes', 'mail_aliases']
            LOOP
                EXECUTE format('DROP TRIGGER IF EXISTS %I ON __SCHEMA__.%I', name || '_service_open', name);
                EXECUTE format('CREATE TRIGGER %I BEFORE INSERT ON __SCHEMA__.%I FOR EACH ROW '
                    'EXECUTE FUNCTION __SCHEMA__.rystem_service_open()', name || '_service_open', name);
            END LOOP;
        END
        $block$;

        -- Where one row points at another, the key includes the service: nothing crosses, whatever code writes.
        DO $block$
        DECLARE name text; link text[];
        BEGIN
            FOREACH name IN ARRAY ARRAY['email_domains', 'email_senders', 'email_sender_groups', 'email_api_keys',
                'email_templates', 'mail_mailboxes', 'mail_aliases']
            LOOP
                EXECUTE format('CREATE UNIQUE INDEX IF NOT EXISTS %I ON __SCHEMA__.%I(tenant_id, service_id, id)',
                    name || '_in_service', name);
            END LOOP;
            FOREACH name IN ARRAY ARRAY['email_domains', 'email_sender_groups', 'email_api_keys', 'email_templates',
                'mail_mailboxes', 'mail_aliases', 'marketplace_usage']
            LOOP
                EXECUTE format('ALTER TABLE __SCHEMA__.%I DROP CONSTRAINT IF EXISTS %I, ADD CONSTRAINT %I '
                    'FOREIGN KEY (tenant_id, service_id) REFERENCES __SCHEMA__.organization_services(tenant_id, id)',
                    name, name || '_service_fk', name || '_service_fk');
            END LOOP;
            -- table, column, parent, what deleting the parent does
            FOREACH link SLICE 1 IN ARRAY ARRAY[
                ['email_senders', 'domain_id', 'email_domains', ''],
                ['email_sender_group_members', 'group_id', 'email_sender_groups', ''],
                ['email_sender_group_members', 'sender_id', 'email_senders', ''],
                ['email_api_key_grants', 'key_id', 'email_api_keys', ''],
                ['email_api_key_grants', 'sender_id', 'email_senders', ''],
                ['email_api_key_grants', 'group_id', 'email_sender_groups', ''],
                ['email_template_senders', 'template_id', 'email_templates', ''],
                ['email_template_senders', 'sender_id', 'email_senders', ''],
                ['email_template_keys', 'template_id', 'email_templates', ''],
                ['email_template_keys', 'key_id', 'email_api_keys', ''],
                ['email_outbox', 'sender_id', 'email_senders', ''],
                ['email_outbox', 'key_id', 'email_api_keys', ''],
                ['email_outbox', 'group_id', 'email_sender_groups', ''],
                ['email_outbox', 'template_id', 'email_templates', ''],
                ['mail_addresses', 'domain_id', 'email_domains', ''],
                ['mail_addresses', 'mailbox_id', 'mail_mailboxes', ''],
                ['mail_addresses', 'alias_id', 'mail_aliases', ''],
                ['mail_alias_targets', 'alias_id', 'mail_aliases', ' ON DELETE CASCADE'],
                ['mail_alias_targets', 'mailbox_id', 'mail_mailboxes', ''],
                ['mail_inbound_domains', 'domain_id', 'email_domains', ''],
                ['mail_inbound_domains', 'postmaster_mailbox_id', 'mail_mailboxes', ''],
                ['mail_inbound_domains', 'catch_all_mailbox_id', 'mail_mailboxes', '']]
            LOOP
                name := link[1] || '_' || link[2] || '_service_fk';
                EXECUTE format('ALTER TABLE __SCHEMA__.%I DROP CONSTRAINT IF EXISTS %I, ADD CONSTRAINT %I '
                    'FOREIGN KEY (tenant_id, service_id, %I) REFERENCES __SCHEMA__.%I(tenant_id, service_id, id)',
                    link[1], name, name, link[2], link[3]) || link[4];
            END LOOP;
        END
        $block$;

        -- As migration 057, where all senders and all keys are those of the template's service.
        CREATE OR REPLACE FUNCTION __SCHEMA__.email_template_usable(uuid, uuid, uuid, uuid, integer)
        RETURNS boolean LANGUAGE sql SET search_path = pg_catalog, pg_temp AS $function$
            SELECT EXISTS (
                SELECT 1 FROM __SCHEMA__.email_templates t JOIN __SCHEMA__.email_template_versions v
                    ON v.tenant_id = t.tenant_id AND v.template_id = t.id AND v.number = $5
                WHERE t.tenant_id = $1 AND t.id = $4 AND NOT t.archived AND v.state = 'published'
                    AND EXISTS (SELECT 1 FROM __SCHEMA__.email_senders s
                        WHERE s.tenant_id = $1 AND s.id = $3 AND s.service_id = t.service_id)
                    AND (t.all_senders OR EXISTS (SELECT 1 FROM __SCHEMA__.email_template_senders s
                        WHERE s.tenant_id = $1 AND s.template_id = $4 AND s.sender_id = $3))
                    AND (t.all_keys OR EXISTS (
                        WITH RECURSIVE lineage(id, depth) AS (
                            SELECT $2, 0
                            UNION ALL
                            SELECT k.id, l.depth + 1 FROM lineage l JOIN __SCHEMA__.email_api_keys k
                                ON k.tenant_id = $1 AND k.replaced_by = l.id WHERE l.depth < 100)
                        SELECT 1 FROM lineage l JOIN __SCHEMA__.email_template_keys a
                            ON a.tenant_id = $1 AND a.template_id = $4 AND a.key_id = l.id)));
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.email_template_usable(uuid, uuid, uuid, uuid, integer) FROM PUBLIC;

        -- As migration 022, with the key in the service of its grants.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_api_key_issue(uuid,uuid,bigint,uuid,text,bytea,integer,uuid[],uuid[])
        RETURNS timestamptz LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
        AS $function$
        DECLARE
            instant timestamptz;
            expiration timestamptz;
            services uuid[];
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
            -- A key is of one service: the one of everything it is granted.
            SELECT array_agg(DISTINCT x.service_id) INTO services FROM (
                SELECT s.service_id FROM __SCHEMA__.email_senders s WHERE s.tenant_id=$1 AND s.id=ANY($8)
                UNION ALL SELECT g.service_id FROM __SCHEMA__.email_sender_groups g WHERE g.tenant_id=$1 AND g.id=ANY($9)) x;
            IF cardinality(services) IS DISTINCT FROM 1 THEN RETURN NULL; END IF;
            -- Use a duration of exact UTC days, independent of session timezone / DST.
            expiration := instant + ($7 * interval '24 hours');
            INSERT INTO __SCHEMA__.email_api_keys(tenant_id,id,name,digest,created_at,expires_at,service_id)
                VALUES ($1,$4,$5,$6,instant,expiration,services[1]) ON CONFLICT DO NOTHING;
            IF NOT FOUND THEN RETURN NULL; END IF;
            INSERT INTO __SCHEMA__.email_api_key_grants(tenant_id,key_id,target_kind,target_id)
                SELECT $1,$4,1::smallint,value FROM unnest($8) AS v(value)
                UNION ALL SELECT $1,$4,2::smallint,value FROM unnest($9) AS v(value);
            INSERT INTO __SCHEMA__.email_api_key_audit(id,tenant_id,key_id,actor_administrator_id,action)
                VALUES (gen_random_uuid(),$1,$4,$2,'api_key.issued');
            RETURN expiration;
        END
        $function$;

        -- As migration 061, of one service when asked, saying the service of each message.
        -- tenant, actor, version, message, state, sender, from, to, after, limit, service.
        DROP FUNCTION IF EXISTS __SCHEMA__.rystem_admin_message_list(uuid, uuid, bigint, uuid, text, uuid, timestamptz, timestamptz, uuid, integer);
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_admin_message_list(uuid, uuid, bigint, uuid, text, uuid,
            timestamptz, timestamptz, uuid, integer, uuid)
            RETURNS TABLE (message_id uuid, created_at timestamptz, completed_at timestamptz, origin text, state text,
                failure_code text, sender_id uuid, sender_address text, subject text, retained boolean,
                recipients jsonb, deliveries jsonb, service_id uuid)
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
                    WHERE d.tenant_id = e.tenant_id AND d.message_id = e.id),
                e.service_id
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
                AND ($11 IS NULL OR e.service_id = $11)
            ORDER BY e.created_at DESC, e.id DESC
            LIMIT least(greatest($10, 1), 101)
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_admin_message_list(uuid, uuid, bigint, uuid, text, uuid, timestamptz, timestamptz, uuid, integer, uuid) FROM PUBLIC;

        -- As migration 059, with a sender of another service answered as 2, like one that does not exist.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_admin_outbox_template_test_enqueue(uuid, uuid, bigint, uuid, text,
            text, bytea, text, text, text, text, uuid, integer, bigint, bytea)
            RETURNS TABLE (status integer, message_id uuid, retry_seconds integer)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            #variable_conflict use_column
            DECLARE prior record; template record; accepted record;
            BEGIN
                IF NOT __SCHEMA__.rystem_transport_admin($1, $2, $3)
                    THEN RETURN QUERY SELECT 1, NULL::uuid, NULL::integer; RETURN; END IF;
                IF $6 IS NULL OR $12 IS NULL OR $13 IS NULL OR $14 IS NULL OR $15 IS NULL OR octet_length($15) <> 32
                    OR $11 IS NOT NULL AND (octet_length($11) NOT BETWEEN 1 AND 32768 OR strpos($11, chr(13)) > 0)
                    THEN RETURN QUERY SELECT 9, NULL::uuid, NULL::integer; RETURN; END IF;
                -- The same tenant lock as template changes and acceptance, so nothing changes under the checks.
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 AND t.active FOR UPDATE;
                IF NOT FOUND THEN RETURN QUERY SELECT 1, NULL::uuid, NULL::integer; RETURN; END IF;
                -- A repeated request is answered before anything else is checked or counted.
                SELECT e.id, e.request_fingerprint INTO prior FROM __SCHEMA__.email_outbox e
                    WHERE e.tenant_id = $1 AND e.key_id IS NULL AND e.idempotency_key = $6 COLLATE "C";
                IF FOUND THEN
                    IF prior.request_fingerprint = $15
                        THEN RETURN QUERY SELECT 0, prior.id, NULL::integer;
                        ELSE RETURN QUERY SELECT 13, NULL::uuid, NULL::integer;
                    END IF;
                    RETURN;
                END IF;
                SELECT t.archived, t.all_senders, v.state, v.revision INTO template
                    FROM __SCHEMA__.email_templates t JOIN __SCHEMA__.email_template_versions v
                        ON v.tenant_id = t.tenant_id AND v.template_id = t.id AND v.number = $13
                    WHERE t.tenant_id = $1 AND t.id = $12;
                IF NOT FOUND THEN RETURN QUERY SELECT 14, NULL::uuid, NULL::integer; RETURN; END IF;
                IF template.archived OR template.state NOT IN ('draft', 'published')
                    THEN RETURN QUERY SELECT 11, NULL::uuid, NULL::integer; RETURN; END IF;
                IF template.revision <> $14 THEN RETURN QUERY SELECT 12, NULL::uuid, NULL::integer; RETURN; END IF;
                -- A template is used by the senders of its own service only.
                IF EXISTS (SELECT 1 FROM __SCHEMA__.email_senders s JOIN __SCHEMA__.email_templates t
                        ON t.tenant_id = s.tenant_id AND t.id = $12 AND t.service_id <> s.service_id
                        WHERE s.tenant_id = $1 AND s.id = $4)
                    THEN RETURN QUERY SELECT 2, NULL::uuid, NULL::integer; RETURN; END IF;
                IF NOT template.all_senders AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_template_senders s
                        WHERE s.tenant_id = $1 AND s.template_id = $12 AND s.sender_id = $4)
                    THEN RETURN QUERY SELECT 10, NULL::uuid, NULL::integer; RETURN; END IF;
                SELECT x.status AS outcome, x.message_id AS id, x.retry_seconds AS retry INTO accepted
                    FROM __SCHEMA__.rystem_admin_outbox_test_enqueue($1, $2, $3, $4, $5, $6, $7, $8, $9, $10) x;
                IF accepted.outcome = 0 THEN
                    UPDATE __SCHEMA__.email_outbox SET html_body = $11,
                            fingerprint_version = CASE WHEN $11 IS NULL THEN 1 ELSE 2 END,
                            request_fingerprint = $15, template_id = $12, template_version = $13, template_locale = ''
                        WHERE tenant_id = $1 AND id = accepted.id;
                END IF;
                RETURN QUERY SELECT accepted.outcome, accepted.id, accepted.retry;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_admin_outbox_template_test_enqueue(uuid, uuid, bigint, uuid, text, text, bytea, text, text, text, text, uuid, integer, bigint, bytea) FROM PUBLIC;

        -- As migration 071, with 10 when the sender's service is archived.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_submit_admission(uuid, uuid, text, text[]) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE sender record; selected smallint; instant timestamptz := clock_timestamp();
            BEGIN
                SELECT * INTO sender FROM __SCHEMA__.rystem_submit_sender($1, $2, $3);
                IF NOT FOUND THEN RETURN 1; END IF;
                IF EXISTS (SELECT 1 FROM __SCHEMA__.email_senders s JOIN __SCHEMA__.organization_services v
                        ON v.tenant_id = s.tenant_id AND v.id = s.service_id
                        WHERE s.tenant_id = $1 AND s.id = sender.sender_id AND v.archived_at IS NOT NULL) THEN RETURN 10; END IF;
                IF EXISTS (SELECT 1 FROM __SCHEMA__.marketplace_subscriptions m
                        WHERE m.tenant_id = $1 AND m.state <> 'active') THEN RETURN 9; END IF;
                SELECT c.selected_kind INTO selected FROM __SCHEMA__.email_transport_configurations c
                    LEFT JOIN __SCHEMA__.email_transport_policies p ON p.tenant_id = c.tenant_id
                    WHERE c.tenant_id = $1 AND (c.selected_kind = 1 AND COALESCE(p.allow_platform_relay, true)
                        OR c.selected_kind = 2 AND COALESCE(p.allow_tenant_relay, true) AND c.relay_secret IS NOT NULL
                        OR c.selected_kind = 3 AND __SCHEMA__.rystem_direct_allowed($1));
                IF NOT FOUND THEN RETURN 6; END IF;
                IF selected = 3 AND NOT __SCHEMA__.rystem_direct_domain_ready($1, sender.domain_id) THEN RETURN 7; END IF;
                IF EXISTS (SELECT 1 FROM __SCHEMA__.email_bounce_holds h WHERE h.tenant_id = $1) THEN RETURN 3; END IF;
                IF EXISTS (SELECT 1 FROM __SCHEMA__.email_recipient_suppressions s WHERE s.tenant_id = $1
                        AND s.address = ANY(ARRAY(SELECT lower(v.address COLLATE "C") FROM unnest($4) v(address))))
                    THEN RETURN 2; END IF;
                IF (SELECT count(*) FROM __SCHEMA__.email_outbox e WHERE e.tenant_id = $1 AND e.principal_id = $2
                            AND e.created_at > instant - interval '1 minute') >= 30
                    OR (SELECT COALESCE(sum(cardinality(e.recipients)), 0) FROM __SCHEMA__.email_outbox e
                            WHERE e.tenant_id = $1 AND e.principal_id = $2 AND e.created_at > instant - interval '24 hours')
                        + greatest(cardinality($4), 1) > 1000 THEN RETURN 4; END IF;
                IF (SELECT count(*) FROM __SCHEMA__.email_outbox e
                            WHERE e.tenant_id = $1 AND e.state IN ('pending', 'leased', 'handing_off')) >= 10000
                    OR EXISTS (SELECT 1 FROM __SCHEMA__.email_send_tenant_budget b WHERE b.tenant_id = $1
                            AND b.started_at > instant - interval '1 minute' AND b.attempts >= 200) THEN RETURN 5; END IF;
                RETURN 0;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_submit_admission(uuid, uuid, text, text[]) FROM PUBLIC;

        -- One unit for each recipient, now with the service of the message.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_marketplace_record() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF NEW.origin IN ('api_key', 'mailbox') AND EXISTS (SELECT 1 FROM __SCHEMA__.marketplace_subscriptions m
                        WHERE m.tenant_id = NEW.tenant_id) THEN
                    INSERT INTO __SCHEMA__.marketplace_usage(tenant_id, message_id, meter, quantity, service_id)
                        VALUES (NEW.tenant_id, NEW.id, 'email', cardinality(NEW.recipients), NEW.service_id);
                END IF;
                RETURN NULL;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_marketplace_record() FROM PUBLIC;

        -- The recurring fee as the hub last returned it (013-AC-23).
        ALTER TABLE __SCHEMA__.marketplace_subscriptions ADD COLUMN IF NOT EXISTS fee jsonb;

        -- As migration 071, keeping the fee.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_marketplace_status_apply(jsonb) RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE subscription text := $1->>'subscriptionId'; kept __SCHEMA__.marketplace_subscriptions%ROWTYPE;
                next_state text;
            BEGIN
                PERFORM pg_advisory_xact_lock(hashtextextended('rystem.marketplace:' || subscription, 0));
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = (SELECT m.tenant_id
                    FROM __SCHEMA__.marketplace_subscriptions m WHERE m.subscription_id = subscription) FOR UPDATE;
                SELECT * INTO kept FROM __SCHEMA__.marketplace_subscriptions m WHERE m.subscription_id = subscription
                    FOR UPDATE;
                IF NOT FOUND THEN RETURN false; END IF;
                IF kept.revision <> ($1->>'revision')::bigint THEN
                    UPDATE __SCHEMA__.marketplace_subscriptions m SET status_due = clock_timestamp()
                        WHERE m.subscription_id = subscription AND m.state <> 'unsubscribed';
                    RETURN false;
                END IF;
                next_state := CASE WHEN kept.state = 'unsubscribed' THEN kept.state
                    ELSE COALESCE($1->>'state', kept.state) END;
                UPDATE __SCHEMA__.marketplace_subscriptions m SET state = next_state,
                    state_at = CASE WHEN next_state <> m.state THEN clock_timestamp() ELSE m.state_at END,
                    confirm_due = CASE WHEN next_state IN ('active', 'unsubscribed') THEN NULL ELSE m.confirm_due END,
                    plan_id = COALESCE($1->>'planId', m.plan_id),
                    term_start = COALESCE(($1->>'termStart')::timestamptz, m.term_start),
                    term_end = COALESCE(($1->>'termEnd')::timestamptz, m.term_end),
                    allowances = COALESCE($1->'allowances', m.allowances),
                    -- What a successful read does not say, the hub does not say (an older hub has no fee).
                    fee = CASE WHEN $1->>'error' IS NULL THEN $1->'fee' ELSE m.fee END,
                    status_checked_at = CASE WHEN $1->>'error' IS NULL THEN clock_timestamp() ELSE m.status_checked_at END,
                    status_error = left($1->>'error', 100),
                    status_due = CASE WHEN next_state = 'unsubscribed' THEN NULL
                        ELSE clock_timestamp() + make_interval(secs => ($1->>'nextSeconds')::integer) END,
                    updated_at = clock_timestamp()
                    WHERE m.subscription_id = subscription;
                RETURN true;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_marketplace_status_apply(jsonb) FROM PUBLIC;
        """;
}
