-- ConnectionStrings:PostgresApiKeySendAuthorization.
-- Source: docs/database-runtime.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_api_key_send;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_api_key_send_snapshot(uuid,uuid,uuid),
    rystem.rystem_api_key_send_current(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint)
TO rystem_api_key_send;
