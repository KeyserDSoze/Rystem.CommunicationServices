-- ConnectionStrings:PostgresApiKeyAuthentication.
-- Source: docs/database-runtime.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_api_key_auth;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_api_key_auth_lookup(uuid),
    rystem.rystem_api_key_auth_current(uuid,uuid)
TO rystem_api_key_auth;
