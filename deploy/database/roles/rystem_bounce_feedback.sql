-- ConnectionStrings:PostgresRecipientBounce: DSN intake.
-- Source: docs/database-runtime.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_bounce_feedback;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_api_key_bounce_record(uuid,uuid,text,integer)
TO rystem_bounce_feedback;
