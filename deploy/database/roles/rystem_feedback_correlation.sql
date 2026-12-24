-- ConnectionStrings:PostgresFeedbackCorrelation: DSN intake.
-- Source: docs/database-runtime.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_feedback_correlation;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_api_key_feedback_resolve(uuid)
TO rystem_feedback_correlation;
