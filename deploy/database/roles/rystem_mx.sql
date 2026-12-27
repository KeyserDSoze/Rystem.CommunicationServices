-- ConnectionStrings:PostgresMx: the bounce listener (MailHost, MailHost:Role=mx). It faces the Internet: it may ask
-- whether a return-path name is ours, record what a report says about one delivery, read which feedback providers the
-- operator believes and record a complaint about a message the platform sent, and nothing else.
-- Source: docs/bounce-listener.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_mx;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_feedback_accepts(text),
    rystem.rystem_feedback_record(uuid,text,text,boolean,integer),
    rystem.rystem_feedback_complaint_policy(),
    rystem.rystem_feedback_complaint(uuid,text,uuid,text,text[],text,text)
TO rystem_mx;
