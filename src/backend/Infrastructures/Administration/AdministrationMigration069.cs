namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration069
{
    internal const string Sql = """
        -- Sign-in with an organization's identity provider, the mail settings page of mail users and the service records
        -- mail programs find the servers with (009).

        ALTER TABLE __SCHEMA__.email_dns_connections DROP CONSTRAINT IF EXISTS email_dns_connections_record_types_check,
            ADD CONSTRAINT email_dns_connections_record_types_check
                CHECK (cardinality(record_types) BETWEEN 1 AND 3 AND record_types <@ ARRAY['TXT','MX','SRV']);
        ALTER TABLE __SCHEMA__.email_dns_owned_values DROP CONSTRAINT IF EXISTS email_dns_owned_values_type_check,
            ADD CONSTRAINT email_dns_owned_values_type_check CHECK (type IN ('Txt', 'Mx', 'Srv'));
        ALTER TABLE __SCHEMA__.email_dns_observations DROP CONSTRAINT IF EXISTS email_dns_observations_type_check,
            ADD CONSTRAINT email_dns_observations_type_check CHECK (type IN ('Txt', 'Mx', 'Srv'));

        -- A change in the audit trail is an administrator's or a mail user's own.
        ALTER TABLE __SCHEMA__.mail_audit ALTER COLUMN actor_administrator_id DROP NOT NULL,
            ADD COLUMN IF NOT EXISTS actor_principal_id uuid,
            DROP CONSTRAINT IF EXISTS mail_audit_actor,
            ADD CONSTRAINT mail_audit_actor CHECK (num_nonnulls(actor_administrator_id, actor_principal_id) = 1);

        CREATE TABLE IF NOT EXISTS __SCHEMA__.mail_identity_providers (
            tenant_id uuid NOT NULL REFERENCES __SCHEMA__.tenants(id),
            id uuid NOT NULL,
            name text NOT NULL CHECK (char_length(name) BETWEEN 1 AND 100),
            -- Never changed: it is what linked identities mean.
            issuer text NOT NULL CHECK (issuer LIKE 'https://%' AND length(issuer) <= 300),
            client_id text CHECK (length(client_id) BETWEEN 1 AND 255),
            audiences text[] NOT NULL CHECK (cardinality(audiences) <= 10),
            required_scope text CHECK (length(required_scope) BETWEEN 1 AND 100),
            algorithms text[] NOT NULL CHECK (cardinality(algorithms) BETWEEN 1 AND 9
                AND algorithms <@ ARRAY['RS256','RS384','RS512','PS256','PS384','PS512','ES256','ES384','ES512']),
            link_by_email boolean NOT NULL DEFAULT false,
            enabled boolean NOT NULL DEFAULT true,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (tenant_id, id),
            UNIQUE (tenant_id, issuer)
        );
        CREATE TABLE IF NOT EXISTS __SCHEMA__.mail_identity_links (
            tenant_id uuid NOT NULL,
            id uuid NOT NULL,
            principal_id uuid NOT NULL,
            provider_id uuid NOT NULL,
            subject text NOT NULL CHECK (length(subject) BETWEEN 1 AND 255),
            created_by text NOT NULL CHECK (created_by IN ('administrator', 'email')),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            last_used_at timestamptz,
            PRIMARY KEY (tenant_id, id),
            UNIQUE (tenant_id, provider_id, subject),
            UNIQUE (tenant_id, principal_id, provider_id),
            FOREIGN KEY (tenant_id, principal_id) REFERENCES __SCHEMA__.mail_principals(tenant_id, id) ON DELETE CASCADE,
            FOREIGN KEY (tenant_id, provider_id) REFERENCES __SCHEMA__.mail_identity_providers(tenant_id, id) ON DELETE CASCADE
        );
        -- One-time codes an administrator hands to a mail user. A newer one ends the older ones and their sessions.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.mail_user_invitations (
            tenant_id uuid NOT NULL,
            id uuid NOT NULL,
            principal_id uuid NOT NULL,
            digest bytea NOT NULL UNIQUE CHECK (octet_length(digest) = 32),
            created_by uuid NOT NULL,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            expires_at timestamptz NOT NULL,
            used_at timestamptz,
            revoked_at timestamptz,
            PRIMARY KEY (tenant_id, id),
            FOREIGN KEY (tenant_id, principal_id) REFERENCES __SCHEMA__.mail_principals(tenant_id, id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS mail_user_invitations_principal ON __SCHEMA__.mail_user_invitations(tenant_id, principal_id);
        CREATE TABLE IF NOT EXISTS __SCHEMA__.mail_user_sessions (
            digest bytea PRIMARY KEY CHECK (octet_length(digest) = 32),
            tenant_id uuid NOT NULL,
            principal_id uuid NOT NULL,
            address text NOT NULL,
            link_id uuid,
            invitation_id uuid,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            expires_at timestamptz NOT NULL,
            seen_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            CHECK (num_nonnulls(link_id, invitation_id) = 1),
            FOREIGN KEY (tenant_id, principal_id) REFERENCES __SCHEMA__.mail_principals(tenant_id, id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS mail_user_sessions_age ON __SCHEMA__.mail_user_sessions(expires_at);
        CREATE TABLE IF NOT EXISTS __SCHEMA__.mail_oidc_attempts (
            state_digest bytea PRIMARY KEY CHECK (octet_length(state_digest) = 32),
            tenant_id uuid NOT NULL,
            provider_id uuid NOT NULL,
            address text NOT NULL CHECK (length(address) <= 320),
            nonce text NOT NULL CHECK (length(nonce) <= 100),
            verifier text NOT NULL CHECK (length(verifier) <= 128),
            expires_at timestamptz NOT NULL,
            FOREIGN KEY (tenant_id, provider_id) REFERENCES __SCHEMA__.mail_identity_providers(tenant_id, id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS mail_oidc_attempts_age ON __SCHEMA__.mail_oidc_attempts(expires_at);
        -- Identities that were unlinked: a verified address does not link them again, an administrator may.
        CREATE TABLE IF NOT EXISTS __SCHEMA__.mail_identity_unlinked (
            tenant_id uuid NOT NULL,
            provider_id uuid NOT NULL,
            subject text NOT NULL CHECK (length(subject) BETWEEN 1 AND 255),
            unlinked_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (tenant_id, provider_id, subject),
            FOREIGN KEY (tenant_id, provider_id) REFERENCES __SCHEMA__.mail_identity_providers(tenant_id, id) ON DELETE CASCADE
        );

        DO $block$
        DECLARE name text;
        BEGIN
            FOREACH name IN ARRAY ARRAY['mail_identity_providers','mail_identity_links','mail_user_invitations'] LOOP
                EXECUTE format('ALTER TABLE __SCHEMA__.%I ENABLE ROW LEVEL SECURITY', name);
                EXECUTE format('DROP POLICY IF EXISTS tenant_scope ON __SCHEMA__.%I', name);
                EXECUTE format($policy$CREATE POLICY tenant_scope ON __SCHEMA__.%I
                    USING (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)
                    WITH CHECK (tenant_id = NULLIF(current_setting('rystem.tenant_id', true), '')::uuid)$policy$, name);
            END LOOP;
        END
        $block$;
        -- No policy: only the functions below touch these.
        ALTER TABLE __SCHEMA__.mail_user_sessions ENABLE ROW LEVEL SECURITY;
        ALTER TABLE __SCHEMA__.mail_oidc_attempts ENABLE ROW LEVEL SECURITY;
        ALTER TABLE __SCHEMA__.mail_identity_unlinked ENABLE ROW LEVEL SECURITY;

        -- Kept by the database so that every way of removing and adding a link counts. A link that goes with its
        -- provider or its user is not remembered.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_identity_remember() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                IF TG_OP = 'INSERT' THEN
                    DELETE FROM __SCHEMA__.mail_identity_unlinked
                        WHERE tenant_id = NEW.tenant_id AND provider_id = NEW.provider_id AND subject = NEW.subject;
                ELSE
                    INSERT INTO __SCHEMA__.mail_identity_unlinked(tenant_id, provider_id, subject)
                        SELECT OLD.tenant_id, OLD.provider_id, OLD.subject
                        WHERE EXISTS (SELECT 1 FROM __SCHEMA__.mail_identity_providers p
                                WHERE p.tenant_id = OLD.tenant_id AND p.id = OLD.provider_id)
                            AND EXISTS (SELECT 1 FROM __SCHEMA__.mail_principals u
                                WHERE u.tenant_id = OLD.tenant_id AND u.id = OLD.principal_id)
                        ON CONFLICT DO NOTHING;
                END IF;
                RETURN NULL;
            END
            $function$;
        DROP TRIGGER IF EXISTS mail_identity_links_remember ON __SCHEMA__.mail_identity_links;
        CREATE TRIGGER mail_identity_links_remember AFTER INSERT OR DELETE ON __SCHEMA__.mail_identity_links
            FOR EACH ROW EXECUTE FUNCTION __SCHEMA__.rystem_mail_identity_remember();

        -- address. The user whose own mailbox the address is, while everything behind it is usable. No role is granted
        -- this function.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_account(text) RETURNS TABLE (tenant uuid, principal uuid)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT p.tenant_id, p.id
            FROM __SCHEMA__.mail_addresses a
            JOIN __SCHEMA__.mail_mailboxes m ON m.tenant_id = a.tenant_id AND m.id = a.mailbox_id AND m.kind = 1
                AND m.enabled AND m.deleted_at IS NULL
            JOIN __SCHEMA__.mail_principals p ON p.tenant_id = m.tenant_id AND p.id = m.owner_principal_id AND p.enabled
            JOIN __SCHEMA__.email_domains d ON d.tenant_id = a.tenant_id AND d.id = a.domain_id AND d.enabled AND d.claimed AND NOT d.retired
            JOIN __SCHEMA__.tenants t ON t.id = a.tenant_id AND t.active
            WHERE a.address = $1 AND a.released_at IS NULL
            $function$;

        -- domain. The identity providers of the organization that holds the domain: nothing about any account.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_identity_providers(text)
            RETURNS TABLE (tenant uuid, provider uuid, name text, issuer text, client_id text, audiences text[],
                required_scope text, algorithms text[], link_by_email boolean)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT p.tenant_id, p.id, p.name, p.issuer, p.client_id, p.audiences, p.required_scope, p.algorithms, p.link_by_email
            FROM __SCHEMA__.email_domains d
            JOIN __SCHEMA__.tenants t ON t.id = d.tenant_id AND t.active
            JOIN __SCHEMA__.mail_identity_providers p ON p.tenant_id = d.tenant_id AND p.enabled
            WHERE d.name = $1 AND d.claimed AND d.enabled AND NOT d.retired
            ORDER BY p.name, p.id
            $function$;

        -- address, provider, subject. The link that lets this identity into this address's account: the linked user
        -- must own the address, so no provider reaches another user or another organization.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_token_link(text, uuid, text)
            RETURNS TABLE (tenant uuid, principal uuid, link uuid)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT a.tenant, a.principal, l.id
            FROM __SCHEMA__.rystem_mail_account($1) a
            JOIN __SCHEMA__.mail_identity_providers p ON p.tenant_id = a.tenant AND p.id = $2 AND p.enabled
            JOIN __SCHEMA__.mail_identity_links l ON l.tenant_id = a.tenant AND l.provider_id = p.id
                AND l.principal_id = a.principal AND l.subject = $3
            $function$;

        -- tenant, principal, link, address. Whether a session signed in with a token may go on.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_token_check(uuid, uuid, uuid, text) RETURNS boolean
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT EXISTS (SELECT 1 FROM __SCHEMA__.rystem_mail_account($4) a
                JOIN __SCHEMA__.mail_identity_links l ON l.tenant_id = a.tenant AND l.id = $3 AND l.principal_id = a.principal
                JOIN __SCHEMA__.mail_identity_providers p ON p.tenant_id = l.tenant_id AND p.id = l.provider_id AND p.enabled
                WHERE a.tenant = $1 AND a.principal = $2)
            $function$;

        -- As at schema 64; a sign-in with a linked identity is recorded on its link.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_auth_succeeded(bytea, bytea, bytea, uuid, uuid, text) RETURNS void
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                UPDATE __SCHEMA__.mail_auth_failures SET failures = GREATEST(failures - 1, 0) WHERE key = $1;
                UPDATE __SCHEMA__.mail_auth_failures SET failures = GREATEST(failures - 1, 0) WHERE key = $2;
                UPDATE __SCHEMA__.mail_auth_failures SET failures = GREATEST(failures - 1, 0) WHERE key = $3;
                INSERT INTO __SCHEMA__.mail_auth_sources(account, source, succeeded_at) VALUES ($3, $2, clock_timestamp())
                    ON CONFLICT (account, source) DO UPDATE SET succeeded_at = excluded.succeeded_at;
                UPDATE __SCHEMA__.mail_app_passwords SET last_used_at = clock_timestamp(), last_used_protocol = $6
                    WHERE tenant_id = $4 AND id = $5
                        AND (last_used_at IS NULL OR last_used_at < clock_timestamp() - interval '1 minute' OR last_used_protocol <> $6);
                UPDATE __SCHEMA__.mail_identity_links SET last_used_at = clock_timestamp()
                    WHERE tenant_id = $4 AND id = $5
                        AND (last_used_at IS NULL OR last_used_at < clock_timestamp() - interval '1 minute');
            END
            $function$;

        -- domain. Whether mail programs are answered about it: a mail domain of an active organization.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_user_discovery(text) RETURNS boolean
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT EXISTS (SELECT 1 FROM __SCHEMA__.email_domains d
                JOIN __SCHEMA__.tenants t ON t.id = d.tenant_id AND t.active
                WHERE d.name = $1 AND d.claimed AND d.enabled AND NOT d.retired
                    AND EXISTS (SELECT 1 FROM __SCHEMA__.mail_addresses a WHERE a.tenant_id = d.tenant_id
                        AND a.domain_id = d.id AND a.released_at IS NULL))
            $function$;

        -- state digest, tenant, provider, address, nonce, PKCE verifier. A web sign-in waits ten minutes for its answer.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_user_attempt(bytea, uuid, uuid, text, text, text) RETURNS void
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $2 AND t.active FOR KEY SHARE;
                INSERT INTO __SCHEMA__.mail_oidc_attempts(state_digest, tenant_id, provider_id, address, nonce, verifier, expires_at)
                    VALUES ($1, $2, $3, $4, $5, $6, clock_timestamp() + interval '10 minutes');
                DELETE FROM __SCHEMA__.mail_oidc_attempts WHERE ctid = ANY(ARRAY(SELECT x.ctid FROM __SCHEMA__.mail_oidc_attempts x
                    WHERE x.expires_at < clock_timestamp() LIMIT 10 FOR UPDATE SKIP LOCKED));
            END
            $function$;

        -- state digest. Answered once.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_user_attempt_take(bytea)
            RETURNS TABLE (tenant uuid, provider uuid, address text, nonce text, verifier text)
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            WITH taken AS (DELETE FROM __SCHEMA__.mail_oidc_attempts WHERE state_digest = $1 RETURNING *)
            SELECT tenant_id, provider_id, address, nonce, verifier FROM taken WHERE expires_at > clock_timestamp()
            $function$;

        -- tenant, principal, address, link, invitation, session digest. No role is granted this function.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_user_session_add(uuid, uuid, text, uuid, uuid, bytea) RETURNS void
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            BEGIN
                INSERT INTO __SCHEMA__.mail_user_sessions(digest, tenant_id, principal_id, address, link_id, invitation_id, expires_at)
                    VALUES ($6, $1, $2, $3, $4, $5, clock_timestamp() + interval '1 hour');
                DELETE FROM __SCHEMA__.mail_user_sessions WHERE digest = ANY(ARRAY(SELECT s.digest FROM __SCHEMA__.mail_user_sessions s
                    WHERE s.expires_at < clock_timestamp() LIMIT 10 FOR UPDATE SKIP LOCKED));
                INSERT INTO __SCHEMA__.mail_audit(tenant_id, actor_principal_id, action, subject_id)
                    VALUES ($1, $2, 'user.signed_in', $2);
            END
            $function$;

        -- address, provider, subject, session digest. Opens a session for a linked identity.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_user_session_open(text, uuid, text, bytea) RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE linked record;
            BEGIN
                SELECT * INTO linked FROM __SCHEMA__.rystem_mail_token_link($1, $2, $3);
                IF NOT FOUND THEN RETURN false; END IF;
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = linked.tenant AND t.active FOR KEY SHARE;
                IF NOT FOUND THEN RETURN false; END IF;
                UPDATE __SCHEMA__.mail_identity_links SET last_used_at = clock_timestamp()
                    WHERE tenant_id = linked.tenant AND id = linked.link;
                PERFORM __SCHEMA__.rystem_mail_user_session_add(linked.tenant, linked.principal, $1, linked.link, NULL, $4);
                RETURN true;
            END
            $function$;

        -- address, code digest, session digest. Spends the code and opens the session together.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_user_invited(text, bytea, bytea) RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE owner record; invitation uuid;
            BEGIN
                SELECT * INTO owner FROM __SCHEMA__.rystem_mail_account($1);
                IF NOT FOUND THEN RETURN false; END IF;
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = owner.tenant AND t.active FOR KEY SHARE;
                IF NOT FOUND THEN RETURN false; END IF;
                UPDATE __SCHEMA__.mail_user_invitations i SET used_at = clock_timestamp()
                    WHERE i.digest = $2 AND i.tenant_id = owner.tenant AND i.principal_id = owner.principal
                        AND i.used_at IS NULL AND i.revoked_at IS NULL AND i.expires_at > clock_timestamp()
                    RETURNING i.id INTO invitation;
                IF invitation IS NULL THEN RETURN false; END IF;
                PERFORM __SCHEMA__.rystem_mail_user_session_add(owner.tenant, owner.principal, $1, NULL, invitation, $3);
                RETURN true;
            END
            $function$;

        -- session digest. Who is signed in while the session may go on: an hour at most, 15 minutes idle, and only
        -- while the account, the link and the provider or the invitation may still be used. No role is granted this
        -- function.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_user_live(bytea)
            RETURNS TABLE (tenant uuid, principal uuid, address text, invited boolean, expires timestamptz)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT s.tenant_id, s.principal_id, s.address, s.invitation_id IS NOT NULL, s.expires_at
            FROM __SCHEMA__.mail_user_sessions s
            CROSS JOIN LATERAL __SCHEMA__.rystem_mail_account(s.address) a
            WHERE s.digest = $1 AND s.expires_at > clock_timestamp() AND s.seen_at > clock_timestamp() - interval '15 minutes'
                AND a.tenant = s.tenant_id AND a.principal = s.principal_id
                AND (s.invitation_id IS NOT NULL AND EXISTS (SELECT 1 FROM __SCHEMA__.mail_user_invitations i
                        WHERE i.tenant_id = s.tenant_id AND i.id = s.invitation_id AND i.revoked_at IS NULL)
                    OR s.link_id IS NOT NULL
                        AND __SCHEMA__.rystem_mail_token_check(s.tenant_id, s.principal_id, s.link_id, s.address))
            $function$;

        -- session digest. The live session, kept alive.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_user_session(bytea)
            RETURNS TABLE (address text, display_name text, invited boolean, expires timestamptz)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            #variable_conflict use_column
            DECLARE live record;
            BEGIN
                SELECT * INTO live FROM __SCHEMA__.rystem_mail_user_live($1);
                IF NOT FOUND THEN RETURN; END IF;
                UPDATE __SCHEMA__.mail_user_sessions s SET seen_at = clock_timestamp()
                    WHERE s.digest = $1 AND s.seen_at < clock_timestamp() - interval '30 seconds';
                RETURN QUERY SELECT live.address::text, p.display_name, live.invited::boolean, live.expires::timestamptz
                    FROM __SCHEMA__.mail_principals p WHERE p.tenant_id = live.tenant AND p.id = live.principal;
            END
            $function$;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_user_end(bytea) RETURNS void
            LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DELETE FROM __SCHEMA__.mail_user_sessions WHERE digest = $1
            $function$;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_user_passwords(bytea)
            RETURNS TABLE (id uuid, name text, scopes smallint, created_at timestamptz, expires_at timestamptz,
                revoked_at timestamptz, last_used_at timestamptz, last_used_protocol text)
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT c.id, c.name, c.scopes, c.created_at, c.expires_at, c.revoked_at, c.last_used_at, c.last_used_protocol
            FROM __SCHEMA__.rystem_mail_user_live($1) s
            JOIN __SCHEMA__.mail_app_passwords c ON c.tenant_id = s.tenant AND c.principal_id = s.principal
            ORDER BY (c.revoked_at IS NOT NULL), c.created_at DESC LIMIT 100
            $function$;

        -- tenant, principal. Whether the user may have one more app password: at most 20 in use, and at most 20 made in
        -- a day, revoked ones included, as each leaves a notice and a record behind. No role is granted this function.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_user_password_room(uuid, uuid) RETURNS boolean
            LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            SELECT count(*) FILTER (WHERE c.revoked_at IS NULL AND (c.expires_at IS NULL OR c.expires_at > clock_timestamp())) < 20
                AND count(*) FILTER (WHERE c.created_at > clock_timestamp() - interval '24 hours') < 20
            FROM __SCHEMA__.mail_app_passwords c WHERE c.tenant_id = $1 AND c.principal_id = $2
            $function$;

        -- session digest, content. The signed-in user's organization and address, with a record for the notice about to
        -- be written.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_user_notice_prepare(bytea, uuid)
            RETURNS TABLE (tenant uuid, address text)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE live record; found_address text;
            BEGIN
                SELECT * INTO live FROM __SCHEMA__.rystem_mail_user_live($1);
                IF NOT FOUND THEN RETURN; END IF;
                -- A row of nulls: this user may make no more for now, and nothing is written.
                IF NOT __SCHEMA__.rystem_mail_user_password_room(live.tenant, live.principal) THEN
                    RETURN QUERY SELECT NULL::uuid, NULL::text;
                    RETURN;
                END IF;
                PERFORM set_config('rystem.tenant_id', live.tenant::text, true);
                found_address := __SCHEMA__.rystem_mail_notice_prepare(live.tenant, live.principal, $2);
                IF found_address IS NULL THEN RETURN; END IF;
                RETURN QUERY SELECT live.tenant::uuid, found_address;
            END
            $function$;

        -- session digest, id, name, selector, salt, iterations, digest, scopes, days; then the notice: content, length,
        -- SHA-256, envelope, metadata. 0 issued together with its notice, 1 signed out, 2 too many, 3 no notice.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_user_password_add(bytea, uuid, text, text, bytea, integer, bytea,
            smallint, integer, uuid, bigint, text, bytea, jsonb)
            RETURNS integer LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE live record;
            BEGIN
                SELECT * INTO live FROM __SCHEMA__.rystem_mail_user_live($1);
                IF NOT FOUND THEN RETURN 1; END IF;
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = live.tenant AND t.active FOR KEY SHARE;
                IF NOT FOUND THEN RETURN 1; END IF;
                PERFORM 1 FROM __SCHEMA__.mail_principals p WHERE p.tenant_id = live.tenant AND p.id = live.principal FOR NO KEY UPDATE;
                IF NOT __SCHEMA__.rystem_mail_user_password_room(live.tenant, live.principal) THEN RETURN 2; END IF;
                PERFORM set_config('rystem.tenant_id', live.tenant::text, true);
                IF __SCHEMA__.rystem_mail_notice_deliver(live.tenant, live.principal, $10, $11, $12, $13, $14) = 0 THEN RETURN 3; END IF;
                INSERT INTO __SCHEMA__.mail_app_passwords(tenant_id, id, principal_id, name, selector, salt, iterations, digest, scopes, expires_at)
                    VALUES (live.tenant, $2, live.principal, $3, $4, $5, $6, $7, $8, clock_timestamp() + make_interval(days => $9));
                INSERT INTO __SCHEMA__.mail_audit(tenant_id, actor_principal_id, action, subject_id)
                    VALUES (live.tenant, live.principal, 'app_password.issued', $2);
                RETURN 0;
            END
            $function$;

        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_user_password_revoke(bytea, uuid) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE live record;
            BEGIN
                SELECT * INTO live FROM __SCHEMA__.rystem_mail_user_live($1);
                IF NOT FOUND THEN RETURN 1; END IF;
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = live.tenant FOR KEY SHARE;
                UPDATE __SCHEMA__.mail_app_passwords SET revoked_at = clock_timestamp()
                    WHERE tenant_id = live.tenant AND id = $2 AND principal_id = live.principal AND revoked_at IS NULL;
                IF NOT FOUND THEN RETURN 4; END IF;
                INSERT INTO __SCHEMA__.mail_audit(tenant_id, actor_principal_id, action, subject_id)
                    VALUES (live.tenant, live.principal, 'app_password.revoked', $2);
                RETURN 0;
            END
            $function$;

        -- address, provider, subject, content. Where to write the notice of a link by a verified address: only when the
        -- provider allows it, and neither the user nor the subject is linked with it yet.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_user_link_prepare(text, uuid, text, uuid)
            RETURNS TABLE (tenant uuid, address text)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE owner record; found_address text;
            BEGIN
                SELECT a.tenant, a.principal INTO owner FROM __SCHEMA__.rystem_mail_account($1) a
                    JOIN __SCHEMA__.mail_identity_providers p ON p.tenant_id = a.tenant AND p.id = $2 AND p.enabled
                        AND p.link_by_email
                    WHERE NOT EXISTS (SELECT 1 FROM __SCHEMA__.mail_identity_links l WHERE l.tenant_id = a.tenant
                        AND l.provider_id = p.id AND (l.principal_id = a.principal OR l.subject = $3))
                    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.mail_identity_unlinked u WHERE u.tenant_id = a.tenant
                        AND u.provider_id = p.id AND u.subject = $3);
                IF NOT FOUND THEN RETURN; END IF;
                PERFORM set_config('rystem.tenant_id', owner.tenant::text, true);
                found_address := __SCHEMA__.rystem_mail_notice_prepare(owner.tenant, owner.principal, $4);
                IF found_address IS NULL THEN RETURN; END IF;
                RETURN QUERY SELECT owner.tenant::uuid, found_address;
            END
            $function$;

        -- address, provider, subject, link id, session digest; then the notice. Links, tells and signs in together.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_mail_user_link_by_email(text, uuid, text, uuid, bytea, uuid, bigint,
            text, bytea, jsonb)
            RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE owner record;
            BEGIN
                SELECT a.tenant, a.principal INTO owner FROM __SCHEMA__.rystem_mail_account($1) a
                    JOIN __SCHEMA__.mail_identity_providers p ON p.tenant_id = a.tenant AND p.id = $2 AND p.enabled
                        AND p.link_by_email
                    WHERE NOT EXISTS (SELECT 1 FROM __SCHEMA__.mail_identity_unlinked u WHERE u.tenant_id = a.tenant
                        AND u.provider_id = p.id AND u.subject = $3);
                IF NOT FOUND THEN RETURN false; END IF;
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = owner.tenant AND t.active FOR KEY SHARE;
                IF NOT FOUND THEN RETURN false; END IF;
                INSERT INTO __SCHEMA__.mail_identity_links(tenant_id, id, principal_id, provider_id, subject, created_by)
                    VALUES (owner.tenant, $4, owner.principal, $2, $3, 'email') ON CONFLICT DO NOTHING;
                IF NOT FOUND THEN RETURN false; END IF;
                PERFORM set_config('rystem.tenant_id', owner.tenant::text, true);
                IF __SCHEMA__.rystem_mail_notice_deliver(owner.tenant, owner.principal, $6, $7, $8, $9, $10) = 0 THEN
                    RAISE EXCEPTION 'The notice of a linked identity could not be delivered.';
                END IF;
                INSERT INTO __SCHEMA__.mail_audit(tenant_id, actor_principal_id, action, subject_id)
                    VALUES (owner.tenant, owner.principal, 'identity.linked', $4);
                PERFORM __SCHEMA__.rystem_mail_user_session_add(owner.tenant, owner.principal, $1, $4, NULL, $5);
                RETURN true;
            END
            $function$;

        DO $block$
        DECLARE signature text;
        BEGIN
            FOREACH signature IN ARRAY ARRAY['rystem_mail_account(text)', 'rystem_mail_identity_providers(text)',
                    'rystem_mail_token_link(text,uuid,text)', 'rystem_mail_token_check(uuid,uuid,uuid,text)',
                    'rystem_mail_user_discovery(text)', 'rystem_mail_user_attempt(bytea,uuid,uuid,text,text,text)',
                    'rystem_mail_user_attempt_take(bytea)', 'rystem_mail_user_session_add(uuid,uuid,text,uuid,uuid,bytea)',
                    'rystem_mail_user_session_open(text,uuid,text,bytea)', 'rystem_mail_user_invited(text,bytea,bytea)',
                    'rystem_mail_user_live(bytea)', 'rystem_mail_user_session(bytea)', 'rystem_mail_user_end(bytea)',
                    'rystem_mail_user_passwords(bytea)', 'rystem_mail_user_notice_prepare(bytea,uuid)',
                    'rystem_mail_user_password_add(bytea,uuid,text,text,bytea,integer,bytea,smallint,integer,uuid,bigint,text,bytea,jsonb)',
                    'rystem_mail_user_password_revoke(bytea,uuid)', 'rystem_mail_user_link_prepare(text,uuid,text,uuid)',
                    'rystem_mail_user_password_room(uuid,uuid)', 'rystem_mail_identity_remember()',
                    'rystem_mail_user_link_by_email(text,uuid,text,uuid,bytea,uuid,bigint,text,bytea,jsonb)'] LOOP
                EXECUTE 'REVOKE ALL ON FUNCTION __SCHEMA__.' || signature || ' FROM PUBLIC';
            END LOOP;
        END
        $block$;

        -- As at schema 60; the values of service records compare like MX ones, without case.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_dns_provision_complete(uuid, uuid, uuid, text, jsonb)
            RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE done __SCHEMA__.email_dns_operations%ROWTYPE; resource text; reported jsonb;
            BEGIN
                -- The organization first, as the portal does; the rows written below refer to the domain before it.
                PERFORM 1 FROM __SCHEMA__.tenants t WHERE t.id = $1 FOR KEY SHARE;
                IF $4 IS NULL OR $4 NOT IN ('applied', 'partially_applied', 'conflict', 'failed', 'uncertain', 'cancelled')
                    OR $5 IS NULL OR jsonb_typeof($5) <> 'array' THEN RETURN false; END IF;
                SELECT c.zone_resource INTO resource FROM __SCHEMA__.email_dns_operations o
                JOIN __SCHEMA__.email_dns_connections c ON c.tenant_id = o.tenant_id AND c.id = o.connection_id
                WHERE o.tenant_id = $1 AND o.id = $2;
                SELECT COALESCE(jsonb_agg(CASE WHEN r.value->>'state' = 'Applied' THEN r.value || jsonb_build_object('released',
                    (SELECT COALESCE(jsonb_agg(x.value), '[]'::jsonb) FROM jsonb_array_elements_text(r.value->'removed') x
                    WHERE EXISTS (SELECT 1 FROM __SCHEMA__.email_dns_owned_values v WHERE v.tenant_id = $1
                        AND lower(v.zone_resource) = lower(resource) AND v.name = r.value->>'name' AND v.type = r.value->>'type'
                        AND (v.value = x.value OR v.type IN ('Mx', 'Srv') AND lower(v.value) = lower(x.value)))))
                    ELSE r.value END ORDER BY r.ordinality), '[]'::jsonb)
                INTO reported FROM jsonb_array_elements($5) WITH ORDINALITY r;
                UPDATE __SCHEMA__.email_dns_operations o SET state = $4, results = reported, completed_at = clock_timestamp(),
                    lease_id = NULL, lease_until = NULL
                WHERE o.tenant_id = $1 AND o.id = $2 AND o.lease_id = $3 AND o.state = 'applying'
                    AND o.lease_until > clock_timestamp()
                RETURNING o.* INTO done;
                IF NOT FOUND THEN RETURN false; END IF;
                DELETE FROM __SCHEMA__.email_dns_owned_values v
                USING jsonb_array_elements($5) r, jsonb_array_elements_text(r.value->'removed') x
                WHERE r.value->>'state' = 'Applied' AND v.tenant_id = $1 AND lower(v.zone_resource) = lower(resource)
                    AND v.name = r.value->>'name' AND v.type = r.value->>'type'
                    AND (v.value = x.value OR v.type IN ('Mx', 'Srv') AND lower(v.value) = lower(x.value));
                INSERT INTO __SCHEMA__.email_dns_owned_values (tenant_id, domain_id, zone_resource, name, type, value, operation_id)
                SELECT $1, done.domain_id, resource, r.value->>'name', r.value->>'type', x.value, $2
                FROM jsonb_array_elements($5) r, jsonb_array_elements_text(
                    CASE WHEN jsonb_typeof(r.value->'owned') = 'array' THEN r.value->'owned' ELSE r.value->'added' END) x
                WHERE r.value->>'state' = 'Applied'
                ON CONFLICT (tenant_id, lower(zone_resource), name, type, md5(value)) DO NOTHING;
                INSERT INTO __SCHEMA__.email_dns_audit (tenant_id, subject_id, action) VALUES ($1, $2, 'operation.completed');
                RETURN true;
            END
            $function$;
        """;
}
