namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration063
{
    internal const string Sql = """
        -- Mailboxes (008), inbound mail for them (004 Full mode) and the content references of 001.
        -- Roles: PostgresTenant manages the directory and reads no content; PostgresMx runs the inbound functions
        -- only; PostgresMailAccess is the mailbox store under tenant and mailbox row-level security;
        -- PostgresMailMaintenance runs the bounded purge functions only.

        -- Inbound mail keeps accepting for a while after the last successful ownership proof (008-FR-010).
        ALTER TABLE __SCHEMA__.email_domains ADD COLUMN IF NOT EXISTS last_verified_at timestamptz;
        UPDATE __SCHEMA__.email_domains SET last_verified_at = verified_until - interval '24 hours'
            WHERE last_verified_at IS NULL AND verified_until IS NOT NULL;
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_domain_proof() RETURNS trigger
            LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF NEW.verified_until IS NOT NULL AND (TG_OP = 'INSERT' OR NEW.verified_until IS DISTINCT FROM OLD.verified_until) THEN
                    NEW.last_verified_at := clock_timestamp();
                END IF;
                RETURN NEW;
            END
            $function$;
        DROP TRIGGER IF EXISTS mail_domain_proof ON __SCHEMA__.email_domains;
        CREATE TRIGGER mail_domain_proof BEFORE INSERT OR UPDATE ON __SCHEMA__.email_domains
            FOR EACH ROW EXECUTE FUNCTION __SCHEMA__.rystem_mail_domain_proof();

        -- UIDVALIDITY is nonzero, 32 bits and never comes back (008-FR-013).
        CREATE SEQUENCE IF NOT EXISTS __SCHEMA__.mail_uid_validity AS bigint MINVALUE 1 MAXVALUE 4294967295 NO CYCLE;

        CREATE TABLE IF NOT EXISTS __SCHEMA__.mail_settings (
            tenant_id uuid PRIMARY KEY REFERENCES __SCHEMA__.tenants(id),
            -- The organization's scan policy (001): 0 off, 1 required.
            malware_scan smallint NOT NULL DEFAULT 1 CHECK (malware_scan IN (0, 1)),
            max_message_bytes integer NOT NULL DEFAULT 26214400 CHECK (max_message_bytes BETWEEN 1048576 AND 75497472),
            dmarc_reject_to_junk boolean NOT NULL DEFAULT false,
            allowed_senders text[] NOT NULL DEFAULT '{}' CHECK (cardinality(allowed_senders) <= 200),
            blocked_senders text[] NOT NULL DEFAULT '{}' CHECK (cardinality(blocked_senders) <= 200),
            default_quota_bytes bigint NOT NULL DEFAULT 10737418240 CHECK (default_quota_bytes BETWEEN 1048576 AND 1099511627776),
            default_quota_messages bigint NOT NULL DEFAULT 1000000 CHECK (default_quota_messages BETWEEN 1 AND 10000000),
            trash_junk_days integer NOT NULL DEFAULT 30 CHECK (trash_junk_days BETWEEN 1 AND 3650),
            retention_days integer CHECK (retention_days BETWEEN 30 AND 36500),
            accept_per_minute integer NOT NULL DEFAULT 200 CHECK (accept_per_minute BETWEEN 1 AND 10000),
            version bigint NOT NULL DEFAULT 1
        );

        CREATE TABLE IF NOT EXISTS __SCHEMA__.mail_principals (
            tenant_id uuid NOT NULL REFERENCES __SCHEMA__.tenants(id),
            id uuid NOT NULL,
            login text NOT NULL CHECK (login ~ '^[a-z0-9][a-z0-9._@+-]{0,127}$'),
            display_name text NOT NULL CHECK (char_length(display_name) BETWEEN 1 AND 100),
            enabled boolean NOT NULL DEFAULT true,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (tenant_id, id),
            UNIQUE (tenant_id, login)
        );

        CREATE TABLE IF NOT EXISTS __SCHEMA__.mail_mailboxes (
            tenant_id uuid NOT NULL REFERENCES __SCHEMA__.tenants(id),
            id uuid NOT NULL,
            kind smallint NOT NULL CHECK (kind IN (1, 2)),
            display_name text NOT NULL CHECK (char_length(display_name) BETWEEN 1 AND 100),
            owner_principal_id uuid,
            enabled boolean NOT NULL DEFAULT true,
            hold boolean NOT NULL DEFAULT false,
            quota_bytes bigint NOT NULL CHECK (quota_bytes BETWEEN 1 AND 1099511627776),
            quota_messages bigint NOT NULL CHECK (quota_messages BETWEEN 1 AND 10000000),
            retention_days integer CHECK (retention_days BETWEEN 30 AND 36500),
            used_bytes bigint NOT NULL DEFAULT 0,
            message_count bigint NOT NULL DEFAULT 0,
            modseq bigint NOT NULL DEFAULT 1,
            deleted_at timestamptz,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (tenant_id, id),
            UNIQUE (id),
            FOREIGN KEY (tenant_id, owner_principal_id) REFERENCES __SCHEMA__.mail_principals(tenant_id, id),
            CHECK (kind = 1 OR owner_principal_id IS NULL)
        );

        CREATE TABLE IF NOT EXISTS __SCHEMA__.mail_aliases (
            tenant_id uuid NOT NULL REFERENCES __SCHEMA__.tenants(id),
            id uuid NOT NULL,
            enabled boolean NOT NULL DEFAULT true,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (tenant_id, id)
        );
        CREATE TABLE IF NOT EXISTS __SCHEMA__.mail_alias_targets (
            tenant_id uuid NOT NULL,
            alias_id uuid NOT NULL,
            mailbox_id uuid NOT NULL,
            PRIMARY KEY (tenant_id, alias_id, mailbox_id),
            FOREIGN KEY (tenant_id, alias_id) REFERENCES __SCHEMA__.mail_aliases(tenant_id, id) ON DELETE CASCADE,
            FOREIGN KEY (tenant_id, mailbox_id) REFERENCES __SCHEMA__.mail_mailboxes(tenant_id, id)
        );

        -- One row per address, across all organizations. A deleted address keeps its row, so that nobody else gets
        -- it for 30 days (008-FR-006) and mail for it is refused instead of reaching a catch-all.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.mail_addresses (
            address text PRIMARY KEY CHECK (address = lower(address) AND length(address) <= 254),
            tenant_id uuid NOT NULL,
            domain_id uuid NOT NULL,
            mailbox_id uuid,
            alias_id uuid,
            previous_mailbox_id uuid,
            released_at timestamptz,
            FOREIGN KEY (tenant_id, domain_id) REFERENCES __SCHEMA__.email_domains(tenant_id, id),
            FOREIGN KEY (tenant_id, mailbox_id) REFERENCES __SCHEMA__.mail_mailboxes(tenant_id, id),
            FOREIGN KEY (tenant_id, alias_id) REFERENCES __SCHEMA__.mail_aliases(tenant_id, id),
            CHECK (num_nonnulls(mailbox_id, alias_id) = CASE WHEN released_at IS NULL THEN 1 ELSE 0 END)
        );
        CREATE UNIQUE INDEX IF NOT EXISTS mail_addresses_mailbox ON __SCHEMA__.mail_addresses(mailbox_id) WHERE mailbox_id IS NOT NULL;
        CREATE UNIQUE INDEX IF NOT EXISTS mail_addresses_alias ON __SCHEMA__.mail_addresses(alias_id) WHERE alias_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS mail_addresses_domain ON __SCHEMA__.mail_addresses(tenant_id, domain_id);

        CREATE TABLE IF NOT EXISTS __SCHEMA__.mail_grants (
            tenant_id uuid NOT NULL,
            mailbox_id uuid NOT NULL,
            principal_id uuid NOT NULL,
            -- 1 read, 2 write (with read), 4 send-as.
            rights smallint NOT NULL CHECK (rights IN (1, 3, 4, 5, 7)),
            PRIMARY KEY (tenant_id, mailbox_id, principal_id),
            FOREIGN KEY (tenant_id, mailbox_id) REFERENCES __SCHEMA__.mail_mailboxes(tenant_id, id) ON DELETE CASCADE,
            FOREIGN KEY (tenant_id, principal_id) REFERENCES __SCHEMA__.mail_principals(tenant_id, id) ON DELETE CASCADE
        );

        CREATE TABLE IF NOT EXISTS __SCHEMA__.mail_inbound_domains (
            tenant_id uuid NOT NULL,
            domain_id uuid NOT NULL,
            name text NOT NULL,
            -- 0 disabled, 1 waiting for the MX record, 2 active.
            state smallint NOT NULL DEFAULT 0 CHECK (state IN (0, 1, 2)),
            postmaster_mailbox_id uuid,
            catch_all_mailbox_id uuid,
            mx_checked_at timestamptz,
            version bigint NOT NULL DEFAULT 1,
            PRIMARY KEY (tenant_id, domain_id),
            FOREIGN KEY (tenant_id, domain_id) REFERENCES __SCHEMA__.email_domains(tenant_id, id),
            FOREIGN KEY (tenant_id, postmaster_mailbox_id) REFERENCES __SCHEMA__.mail_mailboxes(tenant_id, id),
            FOREIGN KEY (tenant_id, catch_all_mailbox_id) REFERENCES __SCHEMA__.mail_mailboxes(tenant_id, id),
            CHECK (state = 0 OR postmaster_mailbox_id IS NOT NULL)
        );
        CREATE UNIQUE INDEX IF NOT EXISTS mail_inbound_domains_active ON __SCHEMA__.mail_inbound_domains(name) WHERE state = 2;

        CREATE TABLE IF NOT EXISTS __SCHEMA__.mail_audit (
            id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
            tenant_id uuid NOT NULL REFERENCES __SCHEMA__.tenants(id),
            actor_administrator_id uuid NOT NULL,
            action text NOT NULL CHECK (action ~ '^[a-z_]+\.[a-z_]+$' AND length(action) <= 64),
            subject_id uuid NOT NULL,
            occurred_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );
        CREATE INDEX IF NOT EXISTS mail_audit_tenant ON __SCHEMA__.mail_audit(tenant_id, occurred_at);

        CREATE TABLE IF NOT EXISTS __SCHEMA__.mail_folders (
            tenant_id uuid NOT NULL,
            mailbox_id uuid NOT NULL,
            id uuid NOT NULL DEFAULT gen_random_uuid(),
            name text NOT NULL,
            special smallint NOT NULL DEFAULT 0 CHECK (special BETWEEN 0 AND 6),
            uid_validity bigint NOT NULL,
            uid_next bigint NOT NULL DEFAULT 1 CHECK (uid_next BETWEEN 1 AND 4294967296),
            subscribed boolean NOT NULL DEFAULT true,
            PRIMARY KEY (tenant_id, id),
            UNIQUE (id),
            UNIQUE (mailbox_id, name),
            FOREIGN KEY (tenant_id, mailbox_id) REFERENCES __SCHEMA__.mail_mailboxes(tenant_id, id)
        );
        CREATE UNIQUE INDEX IF NOT EXISTS mail_folders_special ON __SCHEMA__.mail_folders(mailbox_id, special) WHERE special <> 0;

        -- The row exists before the object and goes after it (008-FR-018). Entries count the references.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.mail_content (
            tenant_id uuid NOT NULL REFERENCES __SCHEMA__.tenants(id),
            id uuid NOT NULL,
            length bigint,
            sha256 text,
            envelope bytea CHECK (octet_length(envelope) <= 256),
            stored boolean NOT NULL DEFAULT false,
            refs integer NOT NULL DEFAULT 0 CHECK (refs >= 0),
            unreferenced_at timestamptz DEFAULT clock_timestamp(),
            purge_lease uuid,
            purge_lease_until timestamptz,
            PRIMARY KEY (tenant_id, id)
        );
        CREATE INDEX IF NOT EXISTS mail_content_unreferenced ON __SCHEMA__.mail_content(unreferenced_at) WHERE refs = 0;

        CREATE TABLE IF NOT EXISTS __SCHEMA__.mail_entries (
            tenant_id uuid NOT NULL,
            mailbox_id uuid NOT NULL,
            folder_id uuid NOT NULL,
            uid bigint NOT NULL CHECK (uid BETWEEN 1 AND 4294967295),
            modseq bigint NOT NULL,
            content_id uuid NOT NULL,
            size bigint NOT NULL CHECK (size > 0),
            internal_date timestamptz NOT NULL,
            added_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            flags smallint NOT NULL DEFAULT 0 CHECK (flags BETWEEN 0 AND 31),
            keywords text[] NOT NULL DEFAULT '{}' CHECK (cardinality(keywords) <= 32),
            recent boolean NOT NULL DEFAULT true,
            sent_date timestamptz,
            message_id text,
            subject text,
            sender text,
            recipients text,
            header_block bytea CHECK (octet_length(header_block) <= 65536),
            structure jsonb,
            PRIMARY KEY (folder_id, uid),
            FOREIGN KEY (tenant_id, mailbox_id) REFERENCES __SCHEMA__.mail_mailboxes(tenant_id, id),
            FOREIGN KEY (tenant_id, folder_id) REFERENCES __SCHEMA__.mail_folders(tenant_id, id),
            FOREIGN KEY (tenant_id, content_id) REFERENCES __SCHEMA__.mail_content(tenant_id, id)
        );
        CREATE INDEX IF NOT EXISTS mail_entries_modseq ON __SCHEMA__.mail_entries(tenant_id, mailbox_id, modseq);
        CREATE INDEX IF NOT EXISTS mail_entries_added ON __SCHEMA__.mail_entries(mailbox_id, added_at);
        CREATE INDEX IF NOT EXISTS mail_entries_content ON __SCHEMA__.mail_entries(content_id);

        -- Decoded body text for substring search (008-FR-022): sensitive, removed with the entry.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.mail_search_text (
            tenant_id uuid NOT NULL,
            mailbox_id uuid NOT NULL,
            folder_id uuid NOT NULL,
            uid bigint NOT NULL,
            body text NOT NULL CHECK (octet_length(body) <= 1048576),
            PRIMARY KEY (folder_id, uid),
            FOREIGN KEY (folder_id, uid) REFERENCES __SCHEMA__.mail_entries(folder_id, uid) ON DELETE CASCADE
        );
        -- The trigram index needs pg_trgm, which provision.sh prepare creates as the database administrator.
        -- Without it search still works, by reading one mailbox.
        DO $block$
        DECLARE home text;
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'pg_trgm') THEN
                BEGIN
                    -- In public, so that no capability sees its functions in the application schema.
                    CREATE EXTENSION pg_trgm SCHEMA public;
                EXCEPTION WHEN OTHERS THEN
                    RAISE NOTICE 'pg_trgm is not available: mail search works without its index.';
                END;
            END IF;
            SELECT n.nspname INTO home FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace WHERE e.extname = 'pg_trgm';
            IF home IS NOT NULL THEN
                BEGIN
                    EXECUTE format('CREATE INDEX IF NOT EXISTS mail_search_trigram ON %s.mail_search_text USING gin (body %I.gin_trgm_ops)',
                        '__SCHEMA__', home);
                EXCEPTION WHEN insufficient_privilege THEN
                    RAISE NOTICE 'The mail search index could not be created.';
                END;
            END IF;
        END
        $block$;

        CREATE TABLE IF NOT EXISTS __SCHEMA__.mail_tombstones (
            tenant_id uuid NOT NULL,
            mailbox_id uuid NOT NULL,
            folder_id uuid NOT NULL,
            uid bigint NOT NULL,
            modseq bigint NOT NULL,
            expunged_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (folder_id, uid),
            FOREIGN KEY (tenant_id, folder_id) REFERENCES __SCHEMA__.mail_folders(tenant_id, id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS mail_tombstones_modseq ON __SCHEMA__.mail_tombstones(mailbox_id, modseq);

        -- What arrived, without content or addresses: what the administrator may see (008-FR-025).
        CREATE TABLE IF NOT EXISTS __SCHEMA__.mail_inbound_log (
            id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
            tenant_id uuid NOT NULL,
            mailbox_id uuid NOT NULL,
            received_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            size bigint NOT NULL,
            junk boolean NOT NULL,
            spf text NOT NULL CHECK (length(spf) <= 16),
            dkim text NOT NULL CHECK (length(dkim) <= 16),
            dmarc text NOT NULL CHECK (length(dmarc) <= 16),
            scanned boolean NOT NULL,
            FOREIGN KEY (tenant_id, mailbox_id) REFERENCES __SCHEMA__.mail_mailboxes(tenant_id, id)
        );
        CREATE INDEX IF NOT EXISTS mail_inbound_log_mailbox ON __SCHEMA__.mail_inbound_log(mailbox_id, received_at DESC);

        CREATE TABLE IF NOT EXISTS __SCHEMA__.mail_inbound_rate (
            tenant_id uuid PRIMARY KEY REFERENCES __SCHEMA__.tenants(id),
            window_start timestamptz NOT NULL,
            accepted integer NOT NULL
        );

        DO $block$
        DECLARE name text;
        BEGIN
            FOREACH name IN ARRAY ARRAY['mail_settings','mail_principals','mail_mailboxes','mail_aliases','mail_alias_targets',
                    'mail_addresses','mail_grants','mail_inbound_domains','mail_audit','mail_folders','mail_content',
                    'mail_entries','mail_search_text','mail_tombstones','mail_inbound_log','mail_inbound_rate'] LOOP
                EXECUTE format('ALTER TABLE __SCHEMA__.%I ENABLE ROW LEVEL SECURITY', name);
                EXECUTE format('DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.%I', name);
                IF name IN ('mail_folders','mail_entries','mail_search_text','mail_tombstones') THEN
                    -- Content belongs to one mailbox the caller was given, not only to the organization.
                    EXECUTE format($policy$CREATE POLICY tenant_scope ON __SCHEMA__.%I
                        USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid
                            AND mailbox_id = ANY(string_to_array(NULLIF(current_setting('rystem.mailbox_ids', true), ''), ',')::uuid[]))
                        WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid
                            AND mailbox_id = ANY(string_to_array(NULLIF(current_setting('rystem.mailbox_ids', true), ''), ',')::uuid[]))$policy$, name);
                ELSE
                    EXECUTE format($policy$CREATE POLICY tenant_scope ON __SCHEMA__.%I
                        USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
                        WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)$policy$, name);
                END IF;
            END LOOP;
        END
        $block$;

        -- An address is a local part at one of the organization's own claimed domains.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_address_guard() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF NEW.released_at IS NULL AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.email_domains d
                        WHERE d.tenant_id = NEW.tenant_id AND d.id = NEW.domain_id AND d.claimed AND NOT d.retired
                            AND NEW.address = split_part(NEW.address, '@', 1) || '@' || d.name) THEN
                    RAISE EXCEPTION 'The address does not belong to a claimed domain.' USING ERRCODE = 'check_violation';
                END IF;
                RETURN NEW;
            END
            $function$;
        DROP TRIGGER IF EXISTS mail_address_guard ON __SCHEMA__.mail_addresses;
        CREATE TRIGGER mail_address_guard BEFORE INSERT OR UPDATE ON __SCHEMA__.mail_addresses
            FOR EACH ROW EXECUTE FUNCTION __SCHEMA__.rystem_mail_address_guard();

        -- A domain with mailboxes or aliases is not released (008-FR-011).
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_release_guard() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF NEW.retired AND NOT OLD.retired THEN
                    IF EXISTS (SELECT 1 FROM __SCHEMA__.mail_addresses a
                            WHERE a.tenant_id = NEW.tenant_id AND a.domain_id = NEW.id AND a.released_at IS NULL) THEN
                        RAISE EXCEPTION 'The domain has mailboxes or aliases.' USING ERRCODE = 'restrict_violation';
                    END IF;
                    UPDATE __SCHEMA__.mail_inbound_domains i SET state = 0, version = i.version + 1
                        WHERE i.tenant_id = NEW.tenant_id AND i.domain_id = NEW.id AND i.state <> 0;
                    -- Whoever proves the domain next starts without this organization's old addresses.
                    DELETE FROM __SCHEMA__.mail_addresses a WHERE a.tenant_id = NEW.tenant_id AND a.domain_id = NEW.id
                        AND a.released_at IS NOT NULL;
                END IF;
                RETURN NEW;
            END
            $function$;
        DROP TRIGGER IF EXISTS mail_release_guard ON __SCHEMA__.email_domains;
        CREATE TRIGGER mail_release_guard BEFORE UPDATE ON __SCHEMA__.email_domains
            FOR EACH ROW EXECUTE FUNCTION __SCHEMA__.rystem_mail_release_guard();

        -- Every new mailbox has the standard folders (008-FR-015).
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_default_folders() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                INSERT INTO __SCHEMA__.mail_folders(tenant_id, mailbox_id, name, special, uid_validity)
                SELECT NEW.tenant_id, NEW.id, f.name, f.special, nextval('__SCHEMA__.mail_uid_validity')
                FROM (VALUES ('INBOX', 1), ('Drafts', 2), ('Sent', 3), ('Trash', 4), ('Junk', 5), ('Archive', 6)) AS f(name, special);
                RETURN NEW;
            END
            $function$;
        DROP TRIGGER IF EXISTS mail_default_folders ON __SCHEMA__.mail_mailboxes;
        CREATE TRIGGER mail_default_folders AFTER INSERT ON __SCHEMA__.mail_mailboxes
            FOR EACH ROW EXECUTE FUNCTION __SCHEMA__.rystem_mail_default_folders();

        -- Quota counters and content references follow the entries on every path.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_count_entries() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF TG_OP = 'INSERT' THEN
                    UPDATE __SCHEMA__.mail_mailboxes m SET message_count = m.message_count + 1, used_bytes = m.used_bytes + NEW.size
                        WHERE m.tenant_id = NEW.tenant_id AND m.id = NEW.mailbox_id;
                    UPDATE __SCHEMA__.mail_content c SET refs = c.refs + 1, unreferenced_at = NULL, purge_lease = NULL, purge_lease_until = NULL
                        WHERE c.tenant_id = NEW.tenant_id AND c.id = NEW.content_id;
                    RETURN NEW;
                END IF;
                UPDATE __SCHEMA__.mail_mailboxes m SET message_count = m.message_count - 1, used_bytes = m.used_bytes - OLD.size
                    WHERE m.tenant_id = OLD.tenant_id AND m.id = OLD.mailbox_id;
                UPDATE __SCHEMA__.mail_content c SET refs = c.refs - 1,
                        unreferenced_at = CASE WHEN c.refs = 1 THEN clock_timestamp() END
                    WHERE c.tenant_id = OLD.tenant_id AND c.id = OLD.content_id;
                RETURN OLD;
            END
            $function$;
        DROP TRIGGER IF EXISTS mail_count_entries ON __SCHEMA__.mail_entries;
        CREATE TRIGGER mail_count_entries AFTER INSERT OR DELETE ON __SCHEMA__.mail_entries
            FOR EACH ROW EXECUTE FUNCTION __SCHEMA__.rystem_mail_count_entries();

        -- The caller holds the mailbox row. Allocates MODSEQ and UID and writes one entry (008-FR-013, 014).
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_add(uuid, uuid, uuid, uuid, bigint, integer, text[], timestamptz, jsonb)
            RETURNS bigint LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE next_modseq bigint; next_uid bigint;
            BEGIN
                UPDATE __SCHEMA__.mail_mailboxes m SET modseq = m.modseq + 1
                    WHERE m.tenant_id = $1 AND m.id = $2 RETURNING m.modseq INTO next_modseq;
                UPDATE __SCHEMA__.mail_folders f SET uid_next = f.uid_next + 1
                    WHERE f.tenant_id = $1 AND f.mailbox_id = $2 AND f.id = $3 RETURNING f.uid_next - 1 INTO next_uid;
                IF next_modseq IS NULL OR next_uid IS NULL THEN
                    RAISE EXCEPTION 'No such folder.' USING ERRCODE = 'no_data_found';
                END IF;
                INSERT INTO __SCHEMA__.mail_entries(tenant_id, mailbox_id, folder_id, uid, modseq, content_id, size, internal_date,
                        flags, keywords, sent_date, message_id, subject, sender, recipients, header_block, structure)
                    VALUES ($1, $2, $3, next_uid, next_modseq, $4, $5, $8, $6, COALESCE($7, '{}'),
                        ($9->>'sentAt')::timestamptz, $9->>'messageId', $9->>'subject', $9->>'sender', $9->>'recipients',
                        decode($9->>'headers', 'base64'), NULLIF($9->'structure', 'null'::jsonb));
                IF COALESCE($9->>'body', '') <> '' THEN
                    INSERT INTO __SCHEMA__.mail_search_text(tenant_id, mailbox_id, folder_id, uid, body)
                        VALUES ($1, $2, $3, next_uid, $9->>'body');
                END IF;
                PERFORM pg_notify('rystem_mail', $2::text || ':' || next_modseq);
                RETURN next_uid;
            END
            $function$;

        -- The caller holds the mailbox row. Removes entries of one folder and leaves tombstones.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_expunge(uuid, uuid, uuid, bigint[])
            RETURNS integer LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE next_modseq bigint; removed integer;
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM __SCHEMA__.mail_entries e WHERE e.tenant_id = $1 AND e.mailbox_id = $2
                        AND e.folder_id = $3 AND e.uid = ANY($4)) THEN RETURN 0; END IF;
                UPDATE __SCHEMA__.mail_mailboxes m SET modseq = m.modseq + 1
                    WHERE m.tenant_id = $1 AND m.id = $2 RETURNING m.modseq INTO next_modseq;
                INSERT INTO __SCHEMA__.mail_tombstones(tenant_id, mailbox_id, folder_id, uid, modseq)
                    SELECT e.tenant_id, e.mailbox_id, e.folder_id, e.uid, next_modseq FROM __SCHEMA__.mail_entries e
                    WHERE e.tenant_id = $1 AND e.mailbox_id = $2 AND e.folder_id = $3 AND e.uid = ANY($4);
                DELETE FROM __SCHEMA__.mail_entries e
                    WHERE e.tenant_id = $1 AND e.mailbox_id = $2 AND e.folder_id = $3 AND e.uid = ANY($4);
                GET DIAGNOSTICS removed = ROW_COUNT;
                PERFORM pg_notify('rystem_mail', $2::text || ':' || next_modseq);
                RETURN removed;
            END
            $function$;

        -- The organization first, then the mailbox, as every writer does.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_lock(uuid, uuid)
            RETURNS TABLE (used_bytes bigint, message_count bigint, quota_bytes bigint, quota_messages bigint)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                -- Only within the organization of the caller's own context.
                IF $1 IS DISTINCT FROM NULLIF(current_setting('rystem.tenant_id', true), '')::uuid THEN RETURN; END IF;
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 AND t.active FOR KEY SHARE;
                IF NOT FOUND THEN RETURN; END IF;
                RETURN QUERY SELECT m.used_bytes, m.message_count, m.quota_bytes, m.quota_messages FROM __SCHEMA__.mail_mailboxes m
                    WHERE m.tenant_id = $1 AND m.id = $2 AND m.deleted_at IS NULL FOR UPDATE;
            END
            $function$;

        -- 0 accepted, 1 not hosted, 2 unknown, 3 disabled, 4 over quota, 5 temporary (008-FR-004).
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_resolve(text)
            RETURNS TABLE (status integer, tenant uuid, mailboxes uuid[])
            LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE local_part text; domain_part text; base text; box uuid; group_id uuid; released boolean;
                domain_row record; candidate text;
            BEGIN
                status := 2;
                IF $1 IS NULL OR length($1) > 254 OR $1 <> lower($1) OR array_length(string_to_array($1, '@'), 1) IS DISTINCT FROM 2
                    THEN RETURN NEXT; RETURN; END IF;
                local_part := split_part($1, '@', 1); domain_part := split_part($1, '@', 2);
                SELECT i.tenant_id, i.postmaster_mailbox_id, i.catch_all_mailbox_id, d.enabled, d.claimed, d.retired,
                        d.last_verified_at, t.active
                    INTO domain_row FROM __SCHEMA__.mail_inbound_domains i
                    JOIN __SCHEMA__.email_domains d ON d.tenant_id = i.tenant_id AND d.id = i.domain_id
                    JOIN __SCHEMA__.tenants t ON t.id = i.tenant_id
                    WHERE i.name = domain_part AND i.state = 2;
                IF NOT FOUND OR NOT domain_row.enabled OR domain_row.retired OR NOT domain_row.claimed
                    THEN status := 1; RETURN NEXT; RETURN; END IF;
                tenant := domain_row.tenant_id;
                IF NOT domain_row.active OR domain_row.last_verified_at IS NULL
                        OR domain_row.last_verified_at < clock_timestamp() - interval '72 hours'
                    THEN status := 5; RETURN NEXT; RETURN; END IF;
                base := CASE WHEN position('+' in local_part) > 1 THEN split_part(local_part, '+', 1) || '@' || domain_part END;
                FOREACH candidate IN ARRAY ARRAY[$1, base] LOOP
                    CONTINUE WHEN candidate IS NULL;
                    SELECT a.mailbox_id, a.alias_id, a.released_at IS NOT NULL INTO box, group_id, released
                        FROM __SCHEMA__.mail_addresses a WHERE a.address = candidate AND a.tenant_id = tenant;
                    IF FOUND THEN
                        -- A deleted address is refused, not handed to someone else.
                        IF released THEN
                            IF box IS NULL AND group_id IS NULL AND EXISTS (SELECT 1 FROM __SCHEMA__.mail_addresses a
                                    WHERE a.address = candidate AND a.released_at > clock_timestamp() - interval '720 hours') THEN
                                status := 3; RETURN NEXT; RETURN;
                            END IF;
                        ELSE
                            EXIT;
                        END IF;
                    END IF;
                    IF candidate = $1 AND local_part IN ('postmaster', 'abuse') THEN
                        box := domain_row.postmaster_mailbox_id; EXIT;
                    END IF;
                END LOOP;
                IF box IS NULL AND group_id IS NULL AND split_part(local_part, '+', 1) IN ('postmaster', 'abuse') THEN
                    box := domain_row.postmaster_mailbox_id;
                END IF;
                IF box IS NULL AND group_id IS NULL THEN box := domain_row.catch_all_mailbox_id; END IF;
                IF box IS NULL AND group_id IS NULL THEN status := 2; RETURN NEXT; RETURN; END IF;
                SELECT array_agg(m.id ORDER BY m.id),
                        bool_and(m.used_bytes >= m.quota_bytes OR m.message_count >= m.quota_messages)
                    INTO mailboxes, released
                    FROM __SCHEMA__.mail_mailboxes m
                    WHERE m.tenant_id = tenant AND m.enabled AND m.deleted_at IS NULL AND (m.id = box
                        OR EXISTS (SELECT 1 FROM __SCHEMA__.mail_aliases l
                            JOIN __SCHEMA__.mail_alias_targets x ON x.tenant_id = l.tenant_id AND x.alias_id = l.id
                            WHERE l.tenant_id = tenant AND l.id = group_id AND l.enabled AND x.mailbox_id = m.id));
                status := CASE WHEN mailboxes IS NULL THEN 3 WHEN released THEN 4 ELSE 0 END;
                RETURN NEXT;
            END
            $function$;

        -- The policy the listener applies for one organization, defaults included.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_policy(uuid) RETURNS jsonb
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT jsonb_build_object(
                'scan', COALESCE(s.malware_scan, 1) = 1,
                'maxBytes', COALESCE(s.max_message_bytes, 26214400),
                'rejectToJunk', COALESCE(s.dmarc_reject_to_junk, false),
                'allowed', to_jsonb(COALESCE(s.allowed_senders, '{}')),
                'blocked', to_jsonb(COALESCE(s.blocked_senders, '{}')))
            FROM (VALUES (1)) one LEFT JOIN __SCHEMA__.mail_settings s ON s.tenant_id = $1
            $function$;

        -- The content row before the object, and the organization's acceptance rate (004-FR-021).
        -- 0 reserved, 1 too many messages now, 2 the organization cannot receive.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_reserve(uuid, uuid) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE limit_per_minute integer; count_now integer;
            BEGIN
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 AND t.active FOR KEY SHARE;
                IF NOT FOUND OR $2 IS NULL THEN RETURN 2; END IF;
                SELECT COALESCE((SELECT s.accept_per_minute FROM __SCHEMA__.mail_settings s WHERE s.tenant_id = $1), 200)
                    INTO limit_per_minute;
                INSERT INTO __SCHEMA__.mail_inbound_rate AS r (tenant_id, window_start, accepted)
                    VALUES ($1, clock_timestamp(), 1)
                    ON CONFLICT (tenant_id) DO UPDATE SET
                        window_start = CASE WHEN r.window_start <= clock_timestamp() - interval '1 minute'
                            THEN clock_timestamp() ELSE r.window_start END,
                        accepted = CASE WHEN r.window_start <= clock_timestamp() - interval '1 minute'
                            THEN 1 ELSE LEAST(r.accepted + 1, 1000000) END
                    RETURNING r.accepted INTO count_now;
                IF count_now > limit_per_minute THEN RETURN 1; END IF;
                INSERT INTO __SCHEMA__.mail_content(tenant_id, id) VALUES ($1, $2);
                RETURN 0;
            END
            $function$;

        -- One transaction for every mailbox the recipients resolve to (004-AC-04, FR-026). Only the addresses given
        -- are trusted: the mailboxes are resolved again here. 0 delivered, 1 try again later.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_deliver(uuid, uuid, bigint, text, bytea, text[], jsonb)
            RETURNS integer LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE recipient text; resolved record; boxes uuid[] := '{}'; box uuid; folder uuid; junk boolean; locked integer;
            BEGIN
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 AND t.active FOR KEY SHARE;
                IF NOT FOUND OR $2 IS NULL OR $3 IS NULL OR $3 < 1 OR $4 IS NULL OR $5 IS NULL OR $6 IS NULL OR $7 IS NULL
                    OR cardinality($6) NOT BETWEEN 1 AND 100 THEN RETURN 1; END IF;
                FOREACH recipient IN ARRAY $6 LOOP
                    SELECT * INTO resolved FROM __SCHEMA__.rystem_mail_resolve(recipient);
                    IF resolved.status NOT IN (0, 4) OR resolved.tenant <> $1 THEN RETURN 1; END IF;
                    boxes := boxes || resolved.mailboxes;
                END LOOP;
                SELECT array_agg(DISTINCT x ORDER BY x) INTO boxes FROM unnest(boxes) x;
                PERFORM 1 FROM __SCHEMA__.mail_mailboxes m WHERE m.tenant_id = $1 AND m.id = ANY(boxes) AND m.enabled
                    AND m.deleted_at IS NULL ORDER BY m.id FOR UPDATE;
                GET DIAGNOSTICS locked = ROW_COUNT;
                IF locked <> cardinality(boxes) THEN RETURN 1; END IF;
                UPDATE __SCHEMA__.mail_content c SET stored = true, length = $3, sha256 = $4, envelope = $5
                    WHERE c.tenant_id = $1 AND c.id = $2 AND NOT c.stored;
                IF NOT FOUND THEN RETURN 1; END IF;
                junk := COALESCE(($7->>'junk')::boolean, false);
                FOREACH box IN ARRAY boxes LOOP
                    SELECT f.id INTO folder FROM __SCHEMA__.mail_folders f
                        WHERE f.tenant_id = $1 AND f.mailbox_id = box AND f.special = CASE WHEN junk THEN 5 ELSE 1 END;
                    PERFORM __SCHEMA__.rystem_mail_add($1, box, folder, $2, $3, 0, '{}', clock_timestamp(), $7);
                    INSERT INTO __SCHEMA__.mail_inbound_log(tenant_id, mailbox_id, size, junk, spf, dkim, dmarc, scanned)
                        VALUES ($1, box, $3, junk, COALESCE($7->>'spf', 'none'), COALESCE($7->>'dkim', 'none'),
                            COALESCE($7->>'dmarc', 'none'), COALESCE(($7->>'scanned')::boolean, false));
                END LOOP;
                RETURN 0;
            END
            $function$;

        -- What the administrator sees of one mailbox: counts and what arrived, never content or addresses.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_admin_mailbox(uuid, uuid) RETURNS jsonb
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT jsonb_build_object(
                'folders', (SELECT COALESCE(jsonb_agg(jsonb_build_object('special', f.special,
                        'messages', (SELECT count(*) FROM __SCHEMA__.mail_entries e WHERE e.folder_id = f.id),
                        'unread', (SELECT count(*) FROM __SCHEMA__.mail_entries e WHERE e.folder_id = f.id AND e.flags & 1 = 0))
                    ORDER BY f.special), '[]'::jsonb)
                    FROM __SCHEMA__.mail_folders f WHERE f.tenant_id = m.tenant_id AND f.mailbox_id = m.id AND f.special <> 0),
                'recent', (SELECT COALESCE(jsonb_agg(jsonb_build_object('receivedAt', l.received_at, 'size', l.size,
                        'junk', l.junk, 'spf', l.spf, 'dkim', l.dkim, 'dmarc', l.dmarc, 'scanned', l.scanned)
                        ORDER BY l.received_at DESC), '[]'::jsonb)
                    FROM (SELECT * FROM __SCHEMA__.mail_inbound_log x WHERE x.tenant_id = m.tenant_id AND x.mailbox_id = m.id
                        ORDER BY x.received_at DESC LIMIT 20) l))
            FROM __SCHEMA__.mail_mailboxes m WHERE m.tenant_id = $1 AND m.id = $2
                AND $1 = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid
            $function$;

        -- Retention (008-US-05), bounded per call. A held mailbox is never purged.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_maintain(integer) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE box record; batch record; done integer := 0; step integer; remaining integer := LEAST(GREATEST($1, 1), 1000);
            BEGIN
                -- Expired entries: Trash and Junk by time spent there, and age retention when configured.
                FOR box IN
                    SELECT m.tenant_id, m.id, COALESCE(s.trash_junk_days, 30) AS bin_days,
                        COALESCE(m.retention_days, s.retention_days) AS age_days
                    FROM __SCHEMA__.mail_mailboxes m LEFT JOIN __SCHEMA__.mail_settings s ON s.tenant_id = m.tenant_id
                    WHERE NOT m.hold AND m.deleted_at IS NULL AND EXISTS (
                        SELECT 1 FROM __SCHEMA__.mail_entries e JOIN __SCHEMA__.mail_folders f ON f.id = e.folder_id
                        WHERE e.mailbox_id = m.id AND (f.special IN (4, 5)
                                AND e.added_at < clock_timestamp() - make_interval(days => COALESCE(s.trash_junk_days, 30))
                            OR COALESCE(m.retention_days, s.retention_days) IS NOT NULL AND e.internal_date
                                < clock_timestamp() - make_interval(days => COALESCE(m.retention_days, s.retention_days))))
                    LIMIT 20
                LOOP
                    EXIT WHEN remaining <= 0;
                    PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = box.tenant_id FOR KEY SHARE;
                    PERFORM 1 FROM __SCHEMA__.mail_mailboxes m WHERE m.id = box.id AND NOT m.hold FOR UPDATE SKIP LOCKED;
                    CONTINUE WHEN NOT FOUND;
                    FOR batch IN
                        SELECT v.folder_id, array_agg(v.uid) AS uids FROM (
                            SELECT e.folder_id, e.uid FROM __SCHEMA__.mail_entries e
                            JOIN __SCHEMA__.mail_folders f ON f.id = e.folder_id
                            WHERE e.mailbox_id = box.id AND (f.special IN (4, 5)
                                    AND e.added_at < clock_timestamp() - make_interval(days => box.bin_days)
                                OR box.age_days IS NOT NULL AND e.internal_date
                                    < clock_timestamp() - make_interval(days => box.age_days))
                            LIMIT remaining) v GROUP BY v.folder_id
                    LOOP
                        step := __SCHEMA__.rystem_mail_expunge(box.tenant_id, box.id, batch.folder_id, batch.uids);
                        done := done + step; remaining := remaining - step;
                    END LOOP;
                END LOOP;
                -- Mailboxes deleted more than 30 days ago, their messages first.
                FOR box IN SELECT m.tenant_id, m.id FROM __SCHEMA__.mail_mailboxes m
                    WHERE m.deleted_at < clock_timestamp() - interval '720 hours' AND NOT m.hold
                    ORDER BY m.deleted_at LIMIT 10
                LOOP
                    EXIT WHEN remaining <= 0;
                    PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = box.tenant_id FOR KEY SHARE;
                    PERFORM 1 FROM __SCHEMA__.mail_mailboxes m WHERE m.id = box.id AND NOT m.hold
                        AND m.deleted_at < clock_timestamp() - interval '720 hours' FOR UPDATE SKIP LOCKED;
                    CONTINUE WHEN NOT FOUND;
                    DELETE FROM __SCHEMA__.mail_entries e WHERE (e.folder_id, e.uid) IN (
                        SELECT x.folder_id, x.uid FROM __SCHEMA__.mail_entries x WHERE x.mailbox_id = box.id LIMIT remaining);
                    GET DIAGNOSTICS step = ROW_COUNT;
                    done := done + step; remaining := remaining - step;
                    CONTINUE WHEN EXISTS (SELECT 1 FROM __SCHEMA__.mail_entries x WHERE x.mailbox_id = box.id);
                    DELETE FROM __SCHEMA__.mail_folders f WHERE f.mailbox_id = box.id;
                    DELETE FROM __SCHEMA__.mail_grants g WHERE g.mailbox_id = box.id;
                    DELETE FROM __SCHEMA__.mail_alias_targets x WHERE x.mailbox_id = box.id;
                    DELETE FROM __SCHEMA__.mail_inbound_log l WHERE l.mailbox_id = box.id;
                    UPDATE __SCHEMA__.mail_addresses a SET previous_mailbox_id = NULL WHERE a.previous_mailbox_id = box.id;
                    UPDATE __SCHEMA__.mail_inbound_domains i SET catch_all_mailbox_id = NULL
                        WHERE i.catch_all_mailbox_id = box.id;
                    UPDATE __SCHEMA__.mail_inbound_domains i SET postmaster_mailbox_id = NULL, state = 0
                        WHERE i.postmaster_mailbox_id = box.id;
                    DELETE FROM __SCHEMA__.mail_mailboxes m WHERE m.id = box.id;
                    done := done + 1;
                END LOOP;
                DELETE FROM __SCHEMA__.mail_addresses WHERE ctid IN (SELECT a.ctid FROM __SCHEMA__.mail_addresses a
                    WHERE a.released_at < clock_timestamp() - interval '720 hours' LIMIT 1000);
                DELETE FROM __SCHEMA__.mail_tombstones WHERE ctid IN (SELECT t.ctid FROM __SCHEMA__.mail_tombstones t
                    WHERE t.expunged_at < clock_timestamp() - interval '720 hours' LIMIT 1000);
                DELETE FROM __SCHEMA__.mail_inbound_log WHERE ctid IN (SELECT l.ctid FROM __SCHEMA__.mail_inbound_log l
                    WHERE l.received_at < clock_timestamp() - interval '720 hours' LIMIT 1000);
                RETURN done;
            END
            $function$;

        -- Objects nobody refers to for 7 days, or reserved and never committed: the object is deleted first.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_content_claim(integer)
            RETURNS TABLE (tenant_id uuid, content_id uuid, lease uuid)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            UPDATE __SCHEMA__.mail_content c SET purge_lease = gen_random_uuid(),
                    purge_lease_until = clock_timestamp() + interval '5 minutes'
                WHERE (c.tenant_id, c.id) IN (SELECT x.tenant_id, x.id FROM __SCHEMA__.mail_content x
                    WHERE x.refs = 0 AND x.unreferenced_at < clock_timestamp() - interval '168 hours'
                        AND (x.purge_lease_until IS NULL OR x.purge_lease_until < clock_timestamp())
                    ORDER BY x.unreferenced_at LIMIT LEAST(GREATEST($1, 1), 1000) FOR UPDATE SKIP LOCKED)
                RETURNING c.tenant_id, c.id, c.purge_lease
            $function$;
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_content_purged(uuid, uuid, uuid) RETURNS boolean
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            WITH gone AS (DELETE FROM __SCHEMA__.mail_content c WHERE c.tenant_id = $1 AND c.id = $2 AND c.purge_lease = $3
                AND c.refs = 0 RETURNING 1) SELECT EXISTS (SELECT 1 FROM gone)
            $function$;

        DO $block$
        DECLARE signature text;
        BEGIN
            FOREACH signature IN ARRAY ARRAY['rystem_mail_domain_proof()', 'rystem_mail_address_guard()',
                    'rystem_mail_release_guard()', 'rystem_mail_default_folders()', 'rystem_mail_count_entries()',
                    'rystem_mail_add(uuid,uuid,uuid,uuid,bigint,integer,text[],timestamptz,jsonb)',
                    'rystem_mail_expunge(uuid,uuid,uuid,bigint[])', 'rystem_mail_lock(uuid,uuid)', 'rystem_mail_resolve(text)',
                    'rystem_mail_policy(uuid)', 'rystem_mail_reserve(uuid,uuid)',
                    'rystem_mail_deliver(uuid,uuid,bigint,text,bytea,text[],jsonb)', 'rystem_mail_admin_mailbox(uuid,uuid)',
                    'rystem_mail_maintain(integer)', 'rystem_mail_content_claim(integer)',
                    'rystem_mail_content_purged(uuid,uuid,uuid)'] LOOP
                EXECUTE 'REVOKE ALL ON FUNCTION __SCHEMA__.' || signature || ' FROM PUBLIC';
            END LOOP;
        END
        $block$;
        """;
}
