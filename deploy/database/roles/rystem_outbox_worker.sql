-- ConnectionStrings:PostgresOutboxWorker: dispatch.
-- Source: docs/database-runtime.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_outbox_worker;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_delivery_claim(integer[]),
    rystem.rystem_delivery_route(uuid,uuid,uuid,uuid),
    rystem.rystem_delivery_begin(uuid,uuid,uuid,uuid,uuid,bigint,bigint,bigint),
    rystem.rystem_delivery_complete(uuid,uuid,uuid,uuid,integer[],integer[],integer[],text[],text,double precision),
    rystem.rystem_delivery_release(uuid,uuid,uuid,uuid,double precision),
    rystem.rystem_delivery_content(uuid,uuid,uuid,uuid),
    rystem.rystem_delivery_attachments(uuid,uuid,uuid,uuid),
    rystem.rystem_delivery_scan_record(uuid,uuid,uuid,uuid,uuid,boolean),
    rystem.rystem_delivery_return_path(uuid,uuid,uuid,uuid),
    rystem.rystem_delivery_unsubscribe(uuid,uuid,uuid,uuid),
    rystem.rystem_delivery_backlog(integer[]),
    rystem.rystem_delivery_sending_announce(integer)
TO rystem_outbox_worker;
