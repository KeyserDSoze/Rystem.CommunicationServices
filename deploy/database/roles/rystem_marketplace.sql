-- ConnectionStrings:PostgresMarketplace: the billing hub's events, purchase confirmation, status reading, usage
-- reporting and reading of its cost (feature 013, Azure Marketplace only). Functions only; the role reads no table.
-- Source: docs/database-runtime.md. Schema rystem; the role is created by provision.sh.
GRANT USAGE ON SCHEMA rystem TO rystem_marketplace;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_marketplace_event(jsonb),
    rystem.rystem_marketplace_confirm_claim(integer),
    rystem.rystem_marketplace_confirm_result(text, boolean, text, integer),
    rystem.rystem_marketplace_status_claim(integer),
    rystem.rystem_marketplace_status_apply(jsonb),
    rystem.rystem_marketplace_refused(text),
    rystem.rystem_marketplace_hub_pause(integer),
    rystem.rystem_marketplace_usage_claim(uuid, integer, integer, jsonb),
    rystem.rystem_marketplace_usage_result(uuid, uuid, boolean, text, integer, jsonb),
    rystem.rystem_marketplace_usage_read_claim(integer),
    rystem.rystem_marketplace_usage_read_apply(jsonb),
    rystem.rystem_marketplace_purge()
TO rystem_marketplace;
