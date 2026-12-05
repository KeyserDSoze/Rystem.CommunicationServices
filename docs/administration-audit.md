# Administrative audit and organization settings (#22)

After initial password replacement, authenticate and use the following endpoints:

| Method | Path | Behavior |
|---|---|---|
| GET | /api/admin/organizations/current/audit?limit=50 | Latest own-tenant audit events |
| POST | /api/admin/organizations/current/name | Rename own organization |

Audit returns id, tenantId, actorTenantId, actorAdministratorId, targetAdministratorId (nullable), action, occurredAt. Limit defaults to 50 and accepts 1–100; invalid values return 400. Events include organization.created, organization.renamed, administrator.bootstrapped, administrator.password_changed, administrator.created, administrator.disabled, administrator.enabled. Historical bootstrap/password events before schema 7 are not reconstructed. Audit does not contain passwords, hashes or session tokens. The platform account sees only events targeting its own organization. Events are ordered newest first; this is a bounded recent feed, not a full export.

For rename send JSON `{"name":"New organization name"}` and a valid X-CSRF-TOKEN header. Names are trimmed, 1–120 characters without control characters. Success is 204; invalid data or CSRF is 400, unauthenticated 401, insufficient privilege 403. Repeating the current name does not create another audit event. Tenant IDs in headers/query strings do not change the scope.

Login uses both per-account throttling (five attempts per minute) and direct peer throttling (20 attempts per minute). Requests with no peer share a bucket. Headers such as X-Forwarded-For do not select a bucket. 429 includes Retry-After: 60. Behind a reverse proxy the peer may be shared; trusted ingress configuration must be tested before production (#7/#9/#10).

Upgrade offline to schema 7 and grant INSERT on organization_audit to the scoped role; see [database runtime](database-runtime.md). Tenant suspension/reactivation events are now implemented by #23; audit retention/export remains #24.
