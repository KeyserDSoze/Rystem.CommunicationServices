-- ConnectionStrings:PostgresMailSubmit: how the submission role queues the mail of a signed-in user (009). Five
-- functions, no table. Source: docs/mail-authentication.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_mail_submit;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_submit_check(uuid, uuid, text, text[]),
    rystem.rystem_submit_fits(uuid, integer),
    rystem.rystem_submit_reserve(uuid),
    rystem.rystem_submit_enqueue(uuid, uuid, text, uuid, bigint, text, bytea, text[], integer, integer),
    rystem.rystem_submit_content_refused(uuid, uuid)
TO rystem_mail_submit;
