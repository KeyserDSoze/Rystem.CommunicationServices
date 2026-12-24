# Tenant administrator membership (#16)

These endpoints require an authenticated administrator whose first-access password replacement is complete. Tenant scope is always derived from the session, not a header, query parameter or JSON body. All writes require a fresh valid X-CSRF-TOKEN header.

Base route: /api/admin/organizations/current/administrators

| Method | Path relative to base | Behavior |
|---|---|---|
| GET | (base) | 200; list own tenant's administrators, including disabled accounts |
| POST | (base) | 201; add an administrator |
| POST | /{id}/enabled | 204; disable or re-enable |
| POST | /{id}/reset | 204; give another administrator a temporary password |

Create with JSON:
```json
{
  "username": "second-admin",
  "initialPassword": "REPLACE_WITH_A_UNIQUE_GENERATED_SECRET"
}
```

The example is a placeholder, not a recommended password. Username is case-sensitive, 1–64 ASCII letters, digits, dot, underscore or hyphen. The temporary secret must contain 20–128 characters. The new administrator signs in with the organization's UUID and their username, changes their password, then signs in again.

Set status with JSON `{"enabled":false}` or `{"enabled":true}`. Disabling revokes sessions immediately and prevents login. Re-enabling does not restore previous sessions. The bootstrap administrator and the last enabled administrator cannot be disabled. An enabled administrator awaiting first access counts as enabled; provision and deliver credentials securely before disabling another administrator.

## Passwords

Every signed-in administrator can change their own password on the portal's account page. All their sessions end, known browsers other than the one used are forgotten, and they sign in again.

Reset a colleague with JSON `{"temporaryPassword":"REPLACE_WITH_A_UNIQUE_GENERATED_SECRET"}` (20–128 characters). The colleague's sessions end, their known browsers are forgotten and they must replace the password at next sign-in. A disabled account stays disabled. The answer is 403 for your own account and for the platform administrator, and 404 for an account outside your organization. The event `administrator.password_reset` is audited. There is no e-mail self-service reset.

If nobody can sign in, an operator uses [offline recovery](administrator-recovery.md).

Responses include id, tenantId, username, enabled, mustChangePassword and isPlatformAdministrator, not hashes or temporary credentials. 400 indicates invalid input or CSRF, 401 missing/invalid session, 403 insufficient privilege, 404 target outside the current tenant or absent, 409 duplicate username or forbidden last/bootstrap disable. A same-state update returns 204 without adding another audit event.

Creation and status-change audit events are stored transactionally in PostgreSQL (administrator_audit). No audit retrieval endpoint or physical deletion exists yet. Database roles/RLS, broader audit and lifecycle are tracked in #17. See ADR 0006.

Membership operations use the scoped PostgreSQL role when configured; see [database isolation](database-isolation.md). Complete role separation remains #19.
