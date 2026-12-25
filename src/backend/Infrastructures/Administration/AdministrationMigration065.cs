namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration065
{
    internal const string Sql = """
        -- OQ-031: a mail user is told when an administrator creates or revokes an app password of theirs. The portal
        -- role can put such a notice into the user's own Inbox and can do nothing else with mailboxes.

        -- The content row before the object. Returns the address of the user's own mailbox, or nothing.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_notice_prepare(uuid, uuid, uuid) RETURNS text
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE found_address text;
            BEGIN
                -- Only within the organization of the caller's own context.
                IF $1 IS DISTINCT FROM NULLIF(current_setting('rystem.tenant_id', true), '')::uuid THEN RETURN NULL; END IF;
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 AND t.active FOR KEY SHARE;
                IF NOT FOUND OR $3 IS NULL THEN RETURN NULL; END IF;
                SELECT a.address INTO found_address FROM __SCHEMA__.mail_mailboxes m
                    JOIN __SCHEMA__.mail_addresses a ON a.tenant_id = m.tenant_id AND a.mailbox_id = m.id AND a.released_at IS NULL
                    WHERE m.tenant_id = $1 AND m.kind = 1 AND m.owner_principal_id = $2 AND m.deleted_at IS NULL
                    ORDER BY m.enabled DESC, a.address LIMIT 1;
                IF found_address IS NOT NULL THEN
                    INSERT INTO __SCHEMA__.mail_content(tenant_id, id) VALUES ($1, $3);
                END IF;
                RETURN found_address;
            END
            $function$;

        -- Into the Inbox of every mailbox of the user's own, whatever its quota. Returns how many received it.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_notice_deliver(uuid, uuid, uuid, bigint, text, bytea, jsonb)
            RETURNS integer LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE boxes uuid[]; box uuid; folder uuid;
            BEGIN
                IF $1 IS DISTINCT FROM NULLIF(current_setting('rystem.tenant_id', true), '')::uuid THEN RETURN 0; END IF;
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 AND t.active FOR KEY SHARE;
                IF NOT FOUND OR $4 IS NULL OR $4 < 1 OR $4 > 65536 OR $5 IS NULL OR $6 IS NULL OR $7 IS NULL THEN RETURN 0; END IF;
                SELECT array_agg(locked.id) INTO boxes FROM (
                    SELECT m.id FROM __SCHEMA__.mail_mailboxes m
                        WHERE m.tenant_id = $1 AND m.kind = 1 AND m.owner_principal_id = $2 AND m.deleted_at IS NULL
                        ORDER BY m.id FOR UPDATE) locked;
                IF boxes IS NULL THEN RETURN 0; END IF;
                UPDATE __SCHEMA__.mail_content c SET stored = true, length = $4, sha256 = $5, envelope = $6
                    WHERE c.tenant_id = $1 AND c.id = $3 AND NOT c.stored AND c.refs = 0;
                IF NOT FOUND THEN RETURN 0; END IF;
                FOREACH box IN ARRAY boxes LOOP
                    SELECT f.id INTO folder FROM __SCHEMA__.mail_folders f
                        WHERE f.tenant_id = $1 AND f.mailbox_id = box AND f.special = 1;
                    PERFORM __SCHEMA__.rystem_mail_add($1, box, folder, $3, $4, 0, '{}', clock_timestamp(), $7);
                END LOOP;
                RETURN cardinality(boxes);
            END
            $function$;

        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_mail_notice_prepare(uuid, uuid, uuid) FROM PUBLIC;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_mail_notice_deliver(uuid, uuid, uuid, bigint, text, bytea, jsonb) FROM PUBLIC;
        """;
}
