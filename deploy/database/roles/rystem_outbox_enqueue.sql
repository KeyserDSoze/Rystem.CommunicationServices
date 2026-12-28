-- ConnectionStrings:PostgresEmailOutbox.
-- Source: docs/database-runtime.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_outbox_enqueue;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_api_key_outbox_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],smallint,text,text,bytea),
    rystem.rystem_api_key_unsubscribe_base(),
    rystem.rystem_api_key_unsubscribe(bytea),
    rystem.rystem_api_key_outbox_replay(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,integer),
    rystem.rystem_api_key_content_refused(uuid,uuid),
    rystem.rystem_api_key_content_precheck(uuid,uuid,uuid,integer),
    rystem.rystem_api_key_upload_resolve(uuid,uuid,uuid,uuid[])
TO rystem_outbox_enqueue;
