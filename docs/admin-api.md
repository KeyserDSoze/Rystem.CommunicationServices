# Administrator HTTP API

All paths use the same origin as the future portal. Production requires HTTPS. Production initialization is offline; see [restricted database runtime](database-runtime.md) for role grants and configuration. Development/Testing can still initialize at startup. No default production password. Login accepts optional tenantId; omit it for the bootstrap administrator. See [organization provisioning](organizations.md).

Local development only, with a disposable PostgreSQL database:
```sh
ASPNETCORE_ENVIRONMENT=Development Administration__AllowDevelopmentDefaults=true ConnectionStrings__Postgres='Host=127.0.0.1;Database=rystem_test;Username=rystem;Password=rystem_test' dotnet run --project src/backend/Applications --urls http://127.0.0.1:8081
```
Username/password admin/admin on fresh database; replace immediately. Use a dedicated application database separate from tests. For liveness-only diagnostics explicitly set Administration__Enabled=false.

| Method | Path | Result |
|---|---|---|
| GET | /api/health | Liveness |
| GET | /api/admin/auth/csrf | Request token; stores antiforgery cookie |
| POST | /api/admin/auth/login | JSON username/password/optional tenantId; 200 public state and session cookie, 401 invalid, 429 throttled |
| GET | /api/admin/auth/me | Authenticated state incl. mustChangePassword |
| POST | /api/admin/auth/password | JSON oldPassword/newPassword; 204 and all prior sessions invalidated |
| POST | /api/admin/auth/logout | 204; revokes current session |
| GET | /api/admin/profile | 200 after password replacement; 401 anonymous, 403 first access |
| POST | /api/admin/organizations | Platform admin only; creates organization and first admin |
| GET | /api/admin/organizations | Platform admin only; bounded organization list |
| POST | /api/admin/organizations/{id}/active | Platform admin only; suspend/reactivate tenant |
| GET | /api/admin/organizations/current | Current tenant only, after password replacement |
| GET | /api/admin/organizations/current/audit | Recent own-tenant audit events, limit 1–100 |
| POST | /api/admin/organizations/current/name | Rename own organization with CSRF |
| GET | /api/admin/organizations/current/administrators | List own tenant administrators |
| POST | /api/admin/organizations/current/administrators | Create administrator with mandatory password change |
| POST | /api/admin/organizations/current/administrators/{id}/enabled | Set enabled state, revoke prior sessions |

Send X-CSRF-TOKEN from csrf response with every POST, including login and logout. Fetch a new token after logging in/out; cookies are automatically sent by same-origin browser requests. Never store session tokens in local storage. All admin responses are no-store. Login and password changes are throttled in PostgreSQL (five attempts per minute; 429 with Retry-After). Password replacement requires at least 15 characters, a different password and the previous password; sign in again afterwards.

See [administrator membership](administrators.md) for payloads and status codes. Organization provisioning, membership and their audit events are implemented; broader audit, tenant lifecycle and database isolation remain #17. Production NGINX/Azure trusted TLS termination and shared Data Protection key ring are not yet implemented. See ADR 0004 and issues #7, #9, #13.

See [database isolation](database-isolation.md) for the optional restricted membership/current-organization connection. Production requires separate auth and tenant roles (#20); remaining audit/lifecycle/abuse controls are #21.

See [audit and organization settings](administration-audit.md). Login also limits direct peer attempts to 20 per minute. Forwarded headers are not trusted.

See [organization lifecycle](organization-lifecycle.md) for active status and session revocation. Suspended organizations cannot authenticate.

Email domain routes: see [domain registration and DNS verification](email-domains.md). All writes require CSRF and use the authenticated tenant.
