# Organization lifecycle (#23)

Only the platform administrator, after completing first access, may manage organization lifecycle.

| Method | Path | Behavior |
|---|---|---|
| GET | /api/admin/organizations?limit=50 | List organizations and active status |
| POST | /api/admin/organizations/{id}/active | Suspend or reactivate organization |

Listing returns id, name, createdAt, active; sorted by UUID. Limit is 1–100 (default 50). To continue a page, pass after with the final UUID from the previous page. Empty list indicates no more results. Invalid limits return 400.

To suspend send JSON `{"active":false}`; to reactivate send `{"active":true}`, with a valid X-CSRF-TOKEN. Returns 204 on success (including repeated same-state requests), 400 invalid input/CSRF, 401 missing session, 403 insufficient privilege, 404 unknown organization, 409 attempt to suspend the platform organization. The platform organization is protected from lifecycle changes. Tenant administrators cannot manage other organizations or their own active status.

Suspension revokes all existing sessions, blocks login and password changes, and records an audit event. Reactivation preserves credentials and membership but requires fresh login. Prior sessions cannot revive. State changes are atomic with audit and credential-version changes. After reactivation, the tenant can inspect suspension/reactivation events in its own audit feed. Requests already authorized before suspension may finish reads; writes revalidate status/version.

Upgrade offline to schema 8; grant EXECUTE on rystem_list_organizations(uuid, uuid, bigint, uuid, integer) and rystem_set_organization_active(uuid, uuid, bigint, uuid, boolean) to the auth runtime role only. See [database runtime](database-runtime.md).

Future API key and email delivery restrictions are mandatory acceptance criteria in #4/#5; there is no live mail transport yet. See ADR 0010. Audit retention and deployment verification are #24.
