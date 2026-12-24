-- ConnectionStrings:PostgresDkimSigning.
-- Source: docs/database-runtime.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_signing;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_dkim_signing_snapshot(uuid,uuid),
    rystem.rystem_dkim_signing_current(uuid,uuid,uuid,bigint,bigint)
TO rystem_signing;
