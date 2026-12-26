-- ConnectionStrings:PostgresMailAuth: how the imap and submission roles find out who a client is (009). Eight
-- functions, no table. Source: docs/mail-authentication.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_mail_auth;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_mail_auth_reserve(bytea, bytea, bytea),
    rystem.rystem_mail_auth_lookup(text, text),
    rystem.rystem_mail_auth_succeeded(bytea, bytea, bytea, uuid, uuid, text),
    rystem.rystem_mail_auth_check(uuid, uuid, uuid, text),
    rystem.rystem_mail_auth_refund(bytea, bytea, bytea),
    rystem.rystem_mail_identity_providers(text),
    rystem.rystem_mail_token_link(text, uuid, text),
    rystem.rystem_mail_token_check(uuid, uuid, uuid, text)
TO rystem_mail_auth;
