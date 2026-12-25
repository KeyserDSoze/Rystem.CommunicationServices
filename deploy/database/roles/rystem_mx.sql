-- ConnectionStrings:PostgresMx: the bounce listener (MailHost, MailHost:Role=mx). It faces the Internet: it may ask
-- whether a return-path name is ours and record what a report says about one delivery, and nothing else.
-- Source: docs/bounce-listener.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_mx;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_feedback_accepts(text),
    rystem.rystem_feedback_record(uuid,text,text,boolean,integer)
TO rystem_mx;
