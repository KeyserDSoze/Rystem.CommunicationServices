-- ConnectionStrings:PostgresOutboxWorker: dispatch.
-- Source: docs/database-runtime.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_outbox_worker;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_api_key_outbox_worker_claim(),
    rystem.rystem_api_key_outbox_worker_begin(uuid,uuid,uuid,uuid,bigint,bigint),
    rystem.rystem_api_key_outbox_worker_complete(uuid,uuid,uuid,integer)
TO rystem_outbox_worker;
