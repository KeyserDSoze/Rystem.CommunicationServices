namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration057
{
    internal const string Sql = """
        -- Email templates (feature 011): tenant-owned names, versions and restrictions. Published content never changes.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_templates (
            tenant_id uuid NOT NULL REFERENCES __SCHEMA__.tenants(id),
            id uuid NOT NULL CHECK (id <> '00000000-0000-0000-0000-000000000000'),
            name text COLLATE "C" NOT NULL CHECK (length(name) BETWEEN 1 AND 80),
            current_version integer CHECK (current_version >= 1),
            all_senders boolean NOT NULL DEFAULT true,
            all_keys boolean NOT NULL DEFAULT true,
            archived boolean NOT NULL DEFAULT false,
            revision bigint NOT NULL DEFAULT 0 CHECK (revision >= 0),
            PRIMARY KEY (tenant_id, id)
        );
        CREATE UNIQUE INDEX IF NOT EXISTS email_templates_live_name ON __SCHEMA__.email_templates(tenant_id, name)
            WHERE NOT archived;

        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_template_versions (
            tenant_id uuid NOT NULL,
            template_id uuid NOT NULL,
            number integer NOT NULL CHECK (number >= 1),
            state text NOT NULL DEFAULT 'draft' CHECK (state IN ('draft', 'published', 'retired')),
            revision bigint NOT NULL DEFAULT 0 CHECK (revision >= 0),
            sample_variables text CHECK (octet_length(sample_variables) <= 16384),
            published_at timestamptz,
            published_by uuid,
            PRIMARY KEY (tenant_id, template_id, number),
            FOREIGN KEY (tenant_id, template_id) REFERENCES __SCHEMA__.email_templates(tenant_id, id),
            FOREIGN KEY (tenant_id, published_by) REFERENCES __SCHEMA__.administrators(tenant_id, id),
            CHECK ((state = 'draft') = (published_at IS NULL) AND (state = 'draft') = (published_by IS NULL))
        );
        CREATE UNIQUE INDEX IF NOT EXISTS email_template_one_draft ON __SCHEMA__.email_template_versions(tenant_id, template_id)
            WHERE state = 'draft';
        ALTER TABLE __SCHEMA__.email_templates DROP CONSTRAINT IF EXISTS email_template_current_version,
            ADD CONSTRAINT email_template_current_version FOREIGN KEY (tenant_id, id, current_version)
                REFERENCES __SCHEMA__.email_template_versions(tenant_id, template_id, number);

        -- The locale '' is the default content; other locales come with 011-US-05.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_template_contents (
            tenant_id uuid NOT NULL,
            template_id uuid NOT NULL,
            number integer NOT NULL,
            locale text NOT NULL DEFAULT '' CHECK (length(locale) <= 35),
            subject text NOT NULL CHECK (octet_length(subject) <= 500),
            html_body text CHECK (octet_length(html_body) <= 49152),
            text_body text CHECK (octet_length(text_body) <= 32768),
            text_generated boolean NOT NULL DEFAULT false,
            PRIMARY KEY (tenant_id, template_id, number, locale),
            FOREIGN KEY (tenant_id, template_id, number)
                REFERENCES __SCHEMA__.email_template_versions(tenant_id, template_id, number)
        );

        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_template_senders (
            tenant_id uuid NOT NULL,
            template_id uuid NOT NULL,
            sender_id uuid NOT NULL,
            PRIMARY KEY (tenant_id, template_id, sender_id),
            FOREIGN KEY (tenant_id, template_id) REFERENCES __SCHEMA__.email_templates(tenant_id, id),
            FOREIGN KEY (tenant_id, sender_id) REFERENCES __SCHEMA__.email_senders(tenant_id, id)
        );
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_template_keys (
            tenant_id uuid NOT NULL,
            template_id uuid NOT NULL,
            key_id uuid NOT NULL,
            PRIMARY KEY (tenant_id, template_id, key_id),
            FOREIGN KEY (tenant_id, template_id) REFERENCES __SCHEMA__.email_templates(tenant_id, id),
            FOREIGN KEY (tenant_id, key_id) REFERENCES __SCHEMA__.email_api_keys(tenant_id, id)
        );

        -- Who changed what, never content, names or values.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.email_template_audit (
            id uuid PRIMARY KEY,
            tenant_id uuid NOT NULL,
            template_id uuid NOT NULL,
            version_number integer,
            actor_administrator_id uuid NOT NULL,
            action text NOT NULL CHECK (action IN ('template.created', 'template.draft_created', 'template.draft_saved',
                'template.draft_deleted', 'template.published', 'template.activated', 'template.retired',
                'template.usage_changed', 'template.archived')),
            occurred_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (tenant_id, template_id) REFERENCES __SCHEMA__.email_templates(tenant_id, id),
            FOREIGN KEY (tenant_id, actor_administrator_id) REFERENCES __SCHEMA__.administrators(tenant_id, id)
        );
        CREATE INDEX IF NOT EXISTS email_template_audit_tenant ON __SCHEMA__.email_template_audit(tenant_id, occurred_at);

        -- A version moves draft -> published -> retired, and only a draft can change or be discarded.
        CREATE OR REPLACE FUNCTION __SCHEMA__.email_template_guard_version() RETURNS trigger LANGUAGE plpgsql
            SET search_path = pg_catalog, pg_temp AS $function$
        BEGIN
            IF TG_OP = 'DELETE' THEN
                IF OLD.state <> 'draft' THEN
                    RAISE EXCEPTION 'Published template versions are immutable' USING ERRCODE = '23514';
                END IF;
                RETURN OLD;
            END IF;
            IF (NEW.tenant_id, NEW.template_id, NEW.number) IS DISTINCT FROM (OLD.tenant_id, OLD.template_id, OLD.number)
                OR OLD.state <> 'draft' AND NOT (
                    OLD.state = 'published' AND NEW.state = 'retired'
                    AND (NEW.revision, NEW.sample_variables, NEW.published_at, NEW.published_by)
                        IS NOT DISTINCT FROM (OLD.revision, OLD.sample_variables, OLD.published_at, OLD.published_by))
                OR OLD.state = 'draft' AND NEW.state NOT IN ('draft', 'published') THEN
                RAISE EXCEPTION 'Published template versions are immutable' USING ERRCODE = '23514';
            END IF;
            RETURN NEW;
        END
        $function$;
        CREATE OR REPLACE FUNCTION __SCHEMA__.email_template_guard_content() RETURNS trigger LANGUAGE plpgsql
            SET search_path = pg_catalog, pg_temp AS $function$
        BEGIN
            IF TG_OP <> 'INSERT' AND EXISTS (SELECT 1 FROM __SCHEMA__.email_template_versions v
                    WHERE v.tenant_id = OLD.tenant_id AND v.template_id = OLD.template_id AND v.number = OLD.number
                        AND v.state <> 'draft')
                OR TG_OP <> 'DELETE' AND EXISTS (SELECT 1 FROM __SCHEMA__.email_template_versions v
                    WHERE v.tenant_id = NEW.tenant_id AND v.template_id = NEW.template_id AND v.number = NEW.number
                        AND v.state <> 'draft') THEN
                RAISE EXCEPTION 'Published template content is immutable' USING ERRCODE = '23514';
            END IF;
            IF TG_OP = 'DELETE' THEN RETURN OLD; END IF;
            RETURN NEW;
        END
        $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.email_template_guard_version(), __SCHEMA__.email_template_guard_content() FROM PUBLIC;
        DROP TRIGGER IF EXISTS email_template_version_guard ON __SCHEMA__.email_template_versions;
        CREATE TRIGGER email_template_version_guard BEFORE UPDATE OR DELETE ON __SCHEMA__.email_template_versions
            FOR EACH ROW EXECUTE FUNCTION __SCHEMA__.email_template_guard_version();
        DROP TRIGGER IF EXISTS email_template_content_guard ON __SCHEMA__.email_template_contents;
        CREATE TRIGGER email_template_content_guard BEFORE INSERT OR UPDATE OR DELETE ON __SCHEMA__.email_template_contents
            FOR EACH ROW EXECUTE FUNCTION __SCHEMA__.email_template_guard_content();

        ALTER TABLE __SCHEMA__.email_templates ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.email_templates;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_templates
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        ALTER TABLE __SCHEMA__.email_template_versions ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.email_template_versions;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_template_versions
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        ALTER TABLE __SCHEMA__.email_template_contents ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.email_template_contents;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_template_contents
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        ALTER TABLE __SCHEMA__.email_template_senders ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.email_template_senders;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_template_senders
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        ALTER TABLE __SCHEMA__.email_template_keys ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.email_template_keys;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_template_keys
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        ALTER TABLE __SCHEMA__.email_template_audit ENABLE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.email_template_audit;
        CREATE POLICY tenant_scope ON __SCHEMA__.email_template_audit
            USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
            WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid);
        REVOKE ALL ON __SCHEMA__.email_templates, __SCHEMA__.email_template_versions, __SCHEMA__.email_template_contents,
            __SCHEMA__.email_template_senders, __SCHEMA__.email_template_keys, __SCHEMA__.email_template_audit FROM PUBLIC;
        """;
}
