-- ConnectionStrings:Postgres: sign-in, sessions and provisioning. Functions only.
-- Source: docs/database-runtime.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_auth;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_schema_version(),
    rystem.rystem_find_bootstrap(),
    rystem.rystem_find_username(uuid, text),
    rystem.rystem_find_administrator(uuid, uuid),
    rystem.rystem_replace_password(uuid, uuid, bigint, text),
    rystem.rystem_reserve_attempt(text),
    rystem.rystem_create_session(bytea, uuid, uuid, bigint, boolean),
    rystem.rystem_find_session(bytea),
    rystem.rystem_revoke_session(bytea),
    rystem.rystem_provision(uuid, uuid, bigint, uuid, uuid, text, text, text),
    rystem.rystem_list_organizations(uuid, uuid, bigint, uuid, integer),
    rystem.rystem_set_organization_active(uuid, uuid, bigint, uuid, boolean),
    rystem.rystem_find_device(uuid, uuid, bytea[]),
    rystem.rystem_remember_device(bytea, uuid, uuid, bigint, bytea),
    rystem.rystem_reset_password(uuid, uuid, bigint, uuid, text),
    rystem.rystem_mfa_read(uuid, uuid),
    rystem.rystem_mfa_start(uuid, uuid, bigint, bytea),
    rystem.rystem_mfa_confirm(uuid, uuid, bigint, bytea, bigint, bytea[]),
    rystem.rystem_mfa_use_step(uuid, uuid, bytea, bigint),
    rystem.rystem_mfa_use_recovery(uuid, uuid, bytea),
    rystem.rystem_mfa_failed(uuid, uuid),
    rystem.rystem_mfa_recovery_codes(uuid, uuid, bigint, bytea[])
TO rystem_auth;
