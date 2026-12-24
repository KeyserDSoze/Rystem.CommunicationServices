-- ConnectionStrings:PostgresApiKeyIngress: per-source admission.
-- Source: docs/database-runtime.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_api_key_ingress;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_api_key_ingress_reserve(integer)
TO rystem_api_key_ingress;
