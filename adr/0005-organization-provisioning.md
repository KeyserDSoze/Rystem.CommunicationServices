# ADR 0005 — Organization provisioning and tenant-aware authentication

Status: accepted (#14, parent #13).

The existing singleton bootstrap administrator is the initial platform administrator. Its role is derived from the persisted is_bootstrap flag, never from user input. Platform provisioning requires a current authenticated session, completed password replacement, CSRF and the platform role. The transaction rechecks the actor's tenant, identifier, role, credential version and first-access status with a row lock.

Organization creation writes a generated tenant UUID, its first administrator (independent username and salted password hash, forced first-access replacement) and an organization.created audit event in one PostgreSQL transaction. Names are trimmed, 1–120 characters without control characters; usernames are case-sensitive ASCII letters, digits, dot, underscore and hyphen, 1–64 characters. Initial passwords must be 20–128 characters; operators must choose distinct generated secrets. No plaintext credentials are persisted or returned. Organizations may share display names; UUIDs distinguish them.

Login accepts optional tenantId. Omission selects only the bootstrap account, preserving existing clients. Explicit tenantId selects a username only within that tenant; a session's tenant comes from its persisted administrator, never a request header or query. The current-organization route uses the authenticated claim only. The platform role cannot be exercised by tenant administrators. The platform admin cannot impersonate tenants through the current-organization API.

Existing five-attempt/minute PostgreSQL rate limit remains for bootstrap (both login modes); known tenant accounts get their own bucket and unknown accounts share a bounded bucket. Dummy hash verification reduces timing differences on unknown-account login. This is still a conservative fixed-window limiter with denial-of-service/enumeration tradeoffs (429 behavior differs by bucket); per-source/global ingress limits and stronger abuse resistance remain #15/#10.

Migration 003 creates the creation-audit table with actor and target identifiers and a timestamp, not credentials. The audit is transactional, not tamper-proof. No delete, disable, tenant rename, additional administrator, audit retrieval or database RLS is introduced in this increment. Separate migration/runtime roles, tenant-wide audit, last-active-administrator invariants and lifecycle remain #15. Application-level tenant filtering does not alone establish database-wide isolation. No production release before those gates.

Update (#16): additional administrators, enable/disable and membership audit are implemented by ADR 0006. Remaining database isolation, lifecycle and audit work is #17.
