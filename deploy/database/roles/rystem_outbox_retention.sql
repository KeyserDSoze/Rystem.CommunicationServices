-- ConnectionStrings:PostgresOutboxRetention.
-- Source: docs/database-runtime.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_outbox_retention;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_api_key_outbox_retention()
TO rystem_outbox_retention;
