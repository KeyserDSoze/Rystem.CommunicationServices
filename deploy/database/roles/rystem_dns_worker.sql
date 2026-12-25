-- ConnectionStrings:PostgresDnsWorker: proof refresh.
-- Source: docs/database-runtime.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_dns_worker;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_dns_claim(),
    rystem.rystem_dns_complete(uuid,uuid,uuid,bigint,integer),
    rystem.rystem_dns_dkim_claim(),
    rystem.rystem_dns_dkim_complete(uuid,uuid,uuid,bigint,bigint,integer),
    rystem.rystem_dns_readiness_claim(),
    rystem.rystem_dns_readiness_complete(uuid,uuid,uuid,text[])
TO rystem_dns_worker;
