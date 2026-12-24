namespace Rystem.CommunicationServices.Infrastructures.Administration;

internal static class AdministrationMigration044
{
    internal const string Sql = """
        ALTER TABLE __SCHEMA__.administrator_audit DROP CONSTRAINT IF EXISTS administrator_audit_action_check;
        ALTER TABLE __SCHEMA__.administrator_audit ADD CONSTRAINT administrator_audit_action_check
            CHECK (action IN ('administrator.created', 'administrator.disabled', 'administrator.enabled',
                'administrator.bootstrapped', 'administrator.password_changed', 'administrator.password_reset',
                'administrator.recovered'));

        -- A colleague's reset: 0 done, 1 refused, 2 no such account in the actor's organization.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_reset_password(uuid, uuid, bigint, uuid, text) RETURNS integer
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE platform boolean;
            BEGIN
                -- Same lock order as membership changes. Sign-in takes the tenant row too.
                PERFORM t.id FROM __SCHEMA__.tenants t WHERE t.id = $1 AND t.active FOR UPDATE;
                IF NOT FOUND THEN RETURN 1; END IF;
                PERFORM a.id FROM __SCHEMA__.administrators a
                WHERE a.tenant_id = $1 AND a.id = $2 AND a.version = $3 AND a.enabled AND NOT a.must_change_password FOR UPDATE;
                IF NOT FOUND THEN RETURN 1; END IF;
                SELECT a.is_bootstrap INTO platform FROM __SCHEMA__.administrators a WHERE a.tenant_id = $1 AND a.id = $4 FOR UPDATE;
                IF NOT FOUND THEN RETURN 2; END IF;
                IF platform OR $4 = $2 THEN RETURN 1; END IF;
                UPDATE __SCHEMA__.administrators SET password_hash = $5, must_change_password = true, version = version + 1
                WHERE tenant_id = $1 AND id = $4;
                DELETE FROM __SCHEMA__.admin_sessions WHERE tenant_id = $1 AND administrator_id = $4;
                INSERT INTO __SCHEMA__.administrator_audit(id, tenant_id, actor_administrator_id, target_administrator_id, action)
                VALUES (gen_random_uuid(), $1, $2, $4, 'administrator.password_reset');
                RETURN 0;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_reset_password(uuid, uuid, bigint, uuid, text) FROM PUBLIC;

        -- Offline recovery for the schema owner. Never grant it to a runtime role.
        -- A null organization means the platform administrator. $4 names the unknown-account throttle buckets.
        CREATE OR REPLACE FUNCTION __SCHEMA__.rystem_recover_administrator(uuid, text, text, text)
            RETURNS TABLE (recovered_tenant uuid, recovered_administrator uuid)
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
            AS $function$
            DECLARE organization uuid := $1; target uuid; account text;
            BEGIN
                IF organization IS NULL THEN
                    SELECT a.tenant_id INTO organization FROM __SCHEMA__.administrators a WHERE a.is_bootstrap AND a.username = $2;
                END IF;
                PERFORM t.id FROM __SCHEMA__.tenants t WHERE t.id = organization AND t.active FOR UPDATE;
                IF NOT FOUND THEN RETURN; END IF;
                SELECT a.id INTO target FROM __SCHEMA__.administrators a
                WHERE a.tenant_id = organization AND a.username = $2 FOR UPDATE;
                IF NOT FOUND THEN RETURN; END IF;
                UPDATE __SCHEMA__.administrators a
                SET password_hash = $3, must_change_password = true, enabled = true, version = a.version + 1
                WHERE a.tenant_id = organization AND a.id = target;
                DELETE FROM __SCHEMA__.admin_sessions s WHERE s.tenant_id = organization AND s.administrator_id = target;
                DELETE FROM __SCHEMA__.admin_devices d WHERE d.tenant_id = organization AND d.administrator_id = target;
                account := replace(target::text, '-', '');
                DELETE FROM __SCHEMA__.admin_attempt_windows w
                WHERE w.bucket IN ('password:' || account, 'login-account:' || account, 'unknown-account:' || $4)
                    OR w.bucket LIKE 'login:' || account || ':%' OR w.bucket LIKE 'unknown:%:' || $4;
                INSERT INTO __SCHEMA__.administrator_audit(id, tenant_id, actor_administrator_id, target_administrator_id, action)
                VALUES (gen_random_uuid(), organization, target, target, 'administrator.recovered');
                RETURN QUERY SELECT organization, target;
            END
            $function$;
        REVOKE ALL ON FUNCTION __SCHEMA__.rystem_recover_administrator(uuid, text, text, text) FROM PUBLIC;
        """;
}
