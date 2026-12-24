-- ConnectionStrings:PostgresDnsProvisioning: apply DNS operations and compare published records. Functions only.
-- Source: docs/database-runtime.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_dns_provisioning;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_dns_provision_claim(),
    rystem.rystem_dns_provision_complete(uuid, uuid, uuid, text, jsonb),
    rystem.rystem_dns_drift_claim(),
    rystem.rystem_dns_drift_complete(uuid, uuid, text, uuid, text, jsonb)
TO rystem_dns_provisioning;
