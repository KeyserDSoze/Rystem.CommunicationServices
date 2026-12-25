-- ConnectionStrings:PostgresOutboxStatus.
-- Source: docs/database-runtime.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_outbox_status;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_api_key_outbox_status(uuid,uuid,uuid),
    rystem.rystem_api_key_outbox_recipients(uuid,uuid,uuid),
    rystem.rystem_api_key_outbox_events(uuid,uuid,uuid,integer,integer)
TO rystem_outbox_status;
