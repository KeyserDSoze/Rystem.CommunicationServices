-- ConnectionStrings:PostgresEmailUpload: staged attachment uploads of the public API (feature 001).
-- Source: docs/database-runtime.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_email_upload;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_api_key_upload_reserve(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,uuid,text,text,bigint,text,bytea,integer),
    rystem.rystem_api_key_upload_complete(uuid,uuid,bytea,text),
    rystem.rystem_api_key_upload_reject(uuid,uuid),
    rystem.rystem_api_key_upload_release(uuid,uuid,boolean),
    rystem.rystem_api_key_upload_read(uuid,uuid,uuid),
    rystem.rystem_api_key_upload_delete(uuid,uuid,uuid)
TO rystem_email_upload;
