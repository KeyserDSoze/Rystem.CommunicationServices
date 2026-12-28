-- ConnectionStrings:PostgresDelivery: a delivery host (MailHost). Its own login: it can reserve sending addresses
-- and record their checks, which the dispatcher of the web application cannot.
-- Source: docs/direct-mx-operations.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_delivery;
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
    rystem.rystem_delivery_reserve(uuid,uuid,uuid,uuid,text,text[]),
    rystem.rystem_delivery_finish(uuid,uuid,uuid,uuid,text,boolean),
    rystem.rystem_delivery_heartbeat(text,text[],integer[]),
    rystem.rystem_delivery_preflight_claim(text,text[]),
    rystem.rystem_delivery_preflight_complete(text,uuid,bigint,bigint,jsonb),
    rystem.rystem_delivery_backlog(integer[]),
    rystem.rystem_delivery_sending_announce(integer),
    rystem.rystem_delivery_direct_ready(text,text[])
TO rystem_delivery;
