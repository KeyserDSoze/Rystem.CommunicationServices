-- ConnectionStrings:PostgresContentRetention: removes stored content nothing needs any more (feature 001).
-- Source: docs/database-runtime.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_content_retention;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_content_retention_claim(integer),
    rystem.rystem_content_retention_confirm(uuid,uuid)
TO rystem_content_retention;
