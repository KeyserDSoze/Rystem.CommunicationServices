# Administrator HTTP API

All paths use the same origin as the future portal. Production requires HTTPS. Startup runs PostgreSQL migrations and bootstrap. Set ConnectionStrings__Postgres and Administration__InitialPassword via secret configuration on first startup (20–128 characters); remove initial password afterwards. No default production password. The current login supports only the bootstrap account.

Local development only, with a disposable PostgreSQL database:
```sh
ASPNETCORE_ENVIRONMENT=Development Administration__AllowDevelopmentDefaults=true ConnectionStrings__Postgres='Host=127.0.0.1;Database=rystem_test;Username=rystem;Password=rystem_test' dotnet run --project src/backend/Applications --urls http://127.0.0.1:8081
```
Username/password admin/admin on fresh database; replace immediately. Use a dedicated application database separate from tests. For liveness-only diagnostics explicitly set Administration__Enabled=false.

| Method | Path | Result |
|---|---|---|
| GET | /api/health | Liveness |
| GET | /api/admin/auth/csrf | Request token; stores antiforgery cookie |
| POST | /api/admin/auth/login | JSON username/password; 200 public state and session cookie, 401 invalid, 429 throttled |
| GET | /api/admin/auth/me | Authenticated state incl. mustChangePassword |
| POST | /api/admin/auth/password | JSON oldPassword/newPassword; 204 and all prior sessions invalidated |
| POST | /api/admin/auth/logout | 204; revokes current session |
| GET | /api/admin/profile | 200 after password replacement; 401 anonymous, 403 first access |

Send X-CSRF-TOKEN from csrf response with every POST, including login and logout. Fetch a new token after logging in/out; cookies are automatically sent by same-origin browser requests. Never store session tokens in local storage. All admin responses are no-store. Login and password changes are throttled in PostgreSQL (five attempts per minute; 429 with Retry-After). Password replacement requires at least 15 characters, a different password and the previous password; sign in again afterwards.

Limitations: no organization administration, audit trail, production NGINX/Azure trusted TLS termination or shared Data Protection key ring yet. See ADR 0004 and issues #7, #9, #13.
