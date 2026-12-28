# Tenant database isolation (#18)

Migration 005 enables PostgreSQL Row-Level Security on the five tenant-scoped administration tables. The current-organization endpoint and membership endpoints use a dedicated connection if configured.

## Configure a restricted role

Run migrations with the existing schema owner first (for example by starting the application once in an isolated setup). As a database administrator, create a unique LOGIN role with NOSUPERUSER, NOCREATEDB, NOCREATEROLE, NOBYPASSRLS, without membership of the schema/table owner. Set its password through your secret-management process, not in source control. Example grants for a dedicated schema named rystem and role rystem_tenant (replace both identifiers for your environment):

```sql
GRANT USAGE ON SCHEMA rystem TO rystem_tenant;
GRANT SELECT, UPDATE(name) ON rystem.tenants TO rystem_tenant;
GRANT SELECT, INSERT, UPDATE(enabled, version) ON rystem.administrators TO rystem_tenant;
GRANT SELECT, DELETE ON rystem.admin_sessions TO rystem_tenant;
GRANT SELECT, INSERT ON rystem.administrator_audit TO rystem_tenant;
GRANT SELECT ON rystem.organization_audit TO rystem_tenant;
```

Row locks require UPDATE privilege on at least one column of the locked table. Do not grant CREATE on the schema, ownership, role membership, TRUNCATE, or audit UPDATE/DELETE. Review inherited/public privileges; do not use a privileged role. Grant CONNECT to the database if required.

Set ConnectionStrings__PostgresTenant to the restricted role's connection string, with the same database/schema Search Path as ConnectionStrings__Postgres. Store both strings securely. Startup validates the restricted role and RLS tables; it rejects a configured owner/superuser. In a scoped operation the tenant setting is transaction-local and comes from the authenticated identity. Without a tenant context, restricted queries see no tenant rows.

## Limitations

This increment deliberately retains the original privileged connection for migration, bootstrap, login, sessions, password changes and platform provisioning. Omitting PostgresTenant retains the original single-role behavior for development/backward compatibility; it does not provide an RLS boundary. Do not deploy this transitional setup in production. #19 tracks complete role separation, audit/lifecycle and enforcement. RLS does not protect against a compromised application or a role allowed to select arbitrary tenant context.

CI tests use a genuine non-owner login and verify cross-tenant isolation, transaction/pool reset and HTTP membership operations.

Update (#20): the dedicated role is now mandatory outside Development/Testing; authentication/provisioning uses an EXECUTE-only role and migrations run offline. Follow the current [restricted runtime guide](database-runtime.md) rather than the transitional startup procedure above.

Direct delivery (schema 61) adds no table privilege: its tables are reached only through functions, and the delivery host has a login of its own ([database runtime](database-runtime.md#schema-61-direct-delivery-adr-0268)).

Mail events (schema 68) live in `email_events` and `email_event_sequences`, scoped by organization with row security and granted to no runtime role. Triggers of the outbox append them; reading goes through two functions scoped by the sending API key (status login) and one scoped by the current administrator (tenant login) ([ADR 0272](../adr/0272-mail-event-outbox.md)).

Webhooks (schema 76) live in `email_webhook_endpoints`, `email_webhook_deliveries`, `email_webhook_attempts` and `email_webhook_limits` (what an organization asked lately, for its limits), scoped by organization with row security and granted to no runtime role. Administration goes through functions that check the current administrator (tenant login). The dispatcher has a login of its own, `rystem_webhook_dispatch`, which may only claim due deliveries, record their results, postpone them and count them: it reads no table, and a claim returns what one request needs. Signing secrets are encrypted by the application; the database holds no key that reads them ([ADR 0281](../adr/0281-signed-webhooks.md)).
