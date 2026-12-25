-- ConnectionStrings:PostgresEmailOutbox with EmailTemplates:Enabled=true, on top of roles/rystem_outbox_enqueue.sql.
-- provision.sh grant applies it when RYSTEM_EMAIL_TEMPLATES=true. Source: docs/database-runtime.md.
GRANT EXECUTE ON FUNCTION
    rystem.rystem_api_key_outbox_template_replay(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea),
    rystem.rystem_api_key_outbox_template_read(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,uuid,integer),
    rystem.rystem_api_key_outbox_template_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],uuid,integer,bytea,smallint,text,text,bytea)
TO rystem_outbox_enqueue;
