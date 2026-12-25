-- ConnectionStrings:PostgresMailAccess: the mailbox store (008), under row-level security on the organization and the
-- mailboxes given to each transaction. It reads mail; it cannot manage mailboxes, addresses or grants.
-- Source: docs/mailboxes.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_mail_access;
GRANT SELECT ON rystem.mail_principals, rystem.mail_grants, rystem.mail_mailboxes, rystem.mail_settings TO rystem_mail_access;
GRANT UPDATE(modseq) ON rystem.mail_mailboxes TO rystem_mail_access;
-- The address of a mailbox a principal may open, which names it in the IMAP shared namespace (009).
GRANT SELECT(tenant_id, address, mailbox_id) ON rystem.mail_addresses TO rystem_mail_access;
GRANT SELECT, INSERT(tenant_id, mailbox_id, name, uid_validity, subscribed), UPDATE(name, uid_next, subscribed), DELETE
    ON rystem.mail_folders TO rystem_mail_access;
GRANT SELECT, INSERT, UPDATE(flags, keywords, modseq, recent), DELETE ON rystem.mail_entries TO rystem_mail_access;
GRANT SELECT, INSERT, DELETE ON rystem.mail_search_text TO rystem_mail_access;
GRANT SELECT, INSERT ON rystem.mail_tombstones TO rystem_mail_access;
GRANT SELECT, INSERT(tenant_id, id), UPDATE(length, sha256, envelope, stored) ON rystem.mail_content TO rystem_mail_access;
GRANT USAGE ON SEQUENCE rystem.mail_uid_validity TO rystem_mail_access;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_mail_add(uuid, uuid, uuid, uuid, bigint, integer, text[], timestamptz, jsonb),
    rystem.rystem_mail_expunge(uuid, uuid, uuid, bigint[]),
    rystem.rystem_mail_lock(uuid, uuid)
TO rystem_mail_access;
