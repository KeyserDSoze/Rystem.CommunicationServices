# ADR 0031 — Managed sender groups and explicit membership

Status: accepted for internal persistence (#65, parent #27).

Schema 20 stores named groups, explicit sender UUID membership and audit. Composite foreign keys and tenant RLS prevent cross-tenant association. Groups may span verified domains of the same tenant. Names are case-sensitive, ASCII, 1–80 characters, with alphanumeric first/last character. Limit 100 groups per tenant and 100 members per group; no group deletion or renaming in this increment. Listings are bounded to 100 groups.

All mutations lock and recheck the active tenant and current actor first. Mutations of existing groups require expected version; concurrent requests with the same version cannot both change state. Changes increment version and audit atomically. Duplicate additions conflict; removal is allowed even if the group or sender is disabled, or the domain has been retired. Addition requires enabled group and sender, exact current eligible domain, current admission and DB-time proof freshness; the insertion rechecks freshness in SQL. Idempotent enable/disable with a current version does not write or audit.

Membership is administrative intent only; existing memberships are not automatically removed by sender/domain disable or retirement. Group re-enable does not certify its members. Dispatch must resolve enabled group, exact membership and current sender/domain/API-key state independently, with group version in its fence (#28/#62). The existing pure authorization model must be extended before dispatch to account for disabled groups. No API, DI registration or public send yet.

Tenant runtime grants are limited to identity insertion, enabled/version updates, member insertion/deletion and append-only application audit. Auth, DNS and signing roles get no table grants. See database-runtime.md. Real PostgreSQL tests cover cross-domain membership, foreign IDs, concurrent optimistic version checks, audit, disabled state and invalid names. Close after green CI.
