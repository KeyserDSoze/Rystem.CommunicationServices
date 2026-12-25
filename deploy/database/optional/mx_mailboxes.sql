-- Applied after roles/rystem_mx.sql when the listener runs in Mx:Mode Full (provision.sh grant with
-- RYSTEM_INBOUND_MAIL=true). It may resolve a recipient, read the receiving policy, reserve content and deliver
-- what it received; it still reads no table. Source: docs/inbound-smtp.md.
GRANT EXECUTE ON FUNCTION
    rystem.rystem_mail_resolve(text),
    rystem.rystem_mail_policy(uuid),
    rystem.rystem_mail_reserve(uuid, uuid),
    rystem.rystem_mail_deliver(uuid, uuid, bigint, text, bytea, text[], jsonb)
TO rystem_mx;
