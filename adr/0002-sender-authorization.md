# ADR 0002 — Explicit sender grants

Status: accepted. Issues #2, #4.

An API key belongs to exactly one tenant and has an explicit expiration. A grant is action + target kind + target ID. Initial action is email.send; target is one sender or a named group of sender IDs. Groups may span multiple verified domains within one tenant. No implicit wildcard/domain-wide permissions. Every send requires current key, domain and sender records from the authenticated tenant; disabled identities, unverified domains, revoked/expired keys and unknown grants are denied. Group membership is evaluated at send authorization time. Future group changes must be audited.

The pure domain policy is not authentication: it receives trusted server-side data only. Raw API keys never enter this policy. Persistence and authentication, atomic authorization/enqueue, and worker-side revalidation are required before public sending is enabled. Use test-first development and record actual results.

Update (#23): ApiKeyAccess requires the current trusted TenantActive value; EmailAuthorization denies inactive tenants. Persistent API authentication and dispatch must revalidate current tenant state (ADR 0010, #4/#5).

Update (#25): registered domain ownership and verified_until are persisted in email_domains (ADR 0011). All future authorization snapshots must derive Verified from current proof freshness and lifecycle state, not client input.
