# Organizations (issue #14)

After changing the platform administrator's initial password and logging in again, acquire a fresh CSRF token at GET /api/admin/auth/csrf. With the session cookie and X-CSRF-TOKEN header, send:

POST /api/admin/organizations

```json
{
  "name": "Example organization",
  "username": "admin",
  "initialPassword": "REPLACE_WITH_A_UNIQUE_GENERATED_SECRET"
}
```

201 returns id, name and createdAt. Keep the tenant UUID and securely deliver it and the temporary credentials to the intended administrator. Invalid input returns 400, unauthenticated 401, insufficient privilege or first-access restriction 403. The generated UUID, first administrator and creation audit are committed atomically. No plaintext password or hash is returned. The example is a placeholder, not a recommended password.

Tenant administrators sign in via POST /api/admin/auth/login with a fresh CSRF token and JSON containing tenantId, username and password. Omitting tenantId is reserved for the bootstrap account. Change the initial password, then log in again. GET /api/admin/organizations/current returns only the session's own organization after the password change. A supplied tenant header or query cannot change that identity. Login/me/profile expose isPlatformAdministrator for UI decisions; server-side authorization remains authoritative.

The initial organization admin cannot create other organizations. The platform administrator may provision multiple organizations but cannot impersonate them. Creation events contain actor tenant ID, actor administrator ID, target tenant ID, action and timestamp. Additional administrators and status changes are implemented in [administrator membership](administrators.md) (#16). Organization lifecycle, audit access, database roles/RLS and stronger abuse protection are tracked in #17. See ADR 0005.

Organization rename and recent tenant audit feed are described in [administration audit](administration-audit.md) (#22). See [organization lifecycle](organization-lifecycle.md) for platform-only suspension/reactivation (#23).
