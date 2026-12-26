-- ConnectionStrings:PostgresMailUser: the mail settings page and mail program discovery (009). Functions only, no
-- table; what a signed-in user may do is decided by their session inside each function.
-- Source: docs/mail-user-page.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_mail_user;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_mail_auth_reserve(bytea, bytea, bytea),
    rystem.rystem_mail_auth_refund(bytea, bytea, bytea),
    rystem.rystem_mail_auth_succeeded(bytea, bytea, bytea, uuid, uuid, text),
    rystem.rystem_mail_identity_providers(text),
    rystem.rystem_mail_token_link(text, uuid, text),
    rystem.rystem_mail_user_discovery(text),
    rystem.rystem_mail_user_attempt(bytea, uuid, uuid, text, text, text),
    rystem.rystem_mail_user_attempt_take(bytea),
    rystem.rystem_mail_user_session_open(text, uuid, text, bytea),
    rystem.rystem_mail_user_invited(text, bytea, bytea),
    rystem.rystem_mail_user_session(bytea),
    rystem.rystem_mail_user_end(bytea),
    rystem.rystem_mail_user_passwords(bytea),
    rystem.rystem_mail_user_notice_prepare(bytea, uuid),
    rystem.rystem_mail_user_password_add(bytea, uuid, text, text, bytea, integer, bytea, smallint, integer, uuid, bigint, text, bytea, jsonb),
    rystem.rystem_mail_user_password_revoke(bytea, uuid),
    rystem.rystem_mail_user_link_prepare(text, uuid, text, uuid),
    rystem.rystem_mail_user_link_by_email(text, uuid, text, uuid, bytea, uuid, bigint, text, bytea, jsonb)
TO rystem_mail_user;
