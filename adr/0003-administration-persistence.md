# ADR 0003 — Administrator persistence and bootstrap

Status: accepted; first persistence increment (#11, parent #3).

Use Npgsql parameterized SQL against PostgreSQL. Versioned, transactional schema migrations protected by a transaction advisory lock, with schema history. Tenant-aware administrator primary key and tenant foreign key; all normal reads and updates take both tenant and administrator IDs. A dedicated singleton bootstrap query is privileged and must never be exposed publicly. Bootstrap creates the initial tenant and administrator atomically under a database advisory lock and a unique partial index. Concurrent instances cannot create multiple bootstrap administrators. Re-running bootstrap never overwrites existing credentials.

Use ASP.NET Core Identity PasswordHasher (IdentityV3, 210,000 PBKDF2 iterations, random salt). Never store plaintext credentials. New initial production passwords must be 20–128 characters; operators supply a unique generated secret. Explicit development-only mode may use admin/admin. The caller must enforce loopback/development configuration; no startup or HTTP wiring in this increment. Password replacement requires the old password and a different 15–128 character replacement. A compare-and-swap update on the credential version prevents stale concurrent updates; successful replacement clears the first-access flag and increments the version.

Future #12 must implement startup, rate limiting, antiforgery, cookie/session revocation via credential version, forced-change route guard and audit before any public authentication endpoint. Organization lifecycle, RLS or equivalent defense in depth, separate migration/runtime roles and database transport configuration remain open under #3. CI uses an isolated PostgreSQL 17 service; tests use randomly named schemas.

References:
- https://learn.microsoft.com/en-us/aspnet/core/security/authentication/identity-configuration
- https://cheatsheetseries.owasp.org/cheatsheets/Password_Storage_Cheat_Sheet.html
- https://www.npgsql.org/doc/basic-usage.html

Update (#12): startup, HTTP authentication, session revocation and antiforgery are implemented in ADR 0004. Organization and audit remain #13.
