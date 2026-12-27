-- ConnectionStrings:PostgresWebhookDispatch: claims due webhook deliveries and records their results (feature 003).
-- Functions only; the role reads no table. Source: docs/database-runtime.md. Schema rystem; the role is created by
-- provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_webhook_dispatch;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_webhook_claim(integer, integer),
    rystem.rystem_webhook_complete(uuid, uuid, uuid, integer, integer, text, double precision),
    rystem.rystem_webhook_postpone(uuid, uuid, uuid, double precision),
    rystem.rystem_webhook_backlog()
TO rystem_webhook_dispatch;
