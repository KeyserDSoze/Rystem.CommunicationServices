-- ConnectionStrings:PostgresMailMaintenance: mailbox retention and removal of unreferenced content (008), only
-- through bounded functions. Source: docs/mailboxes.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_mail_maintenance;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_mail_maintain(integer),
    rystem.rystem_mail_content_claim(integer),
    rystem.rystem_mail_content_purged(uuid, uuid, uuid)
TO rystem_mail_maintenance;
