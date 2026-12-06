# ADR 0030 — Sender persistence and administrative lifecycle

Status: accepted for internal persistence (#64, parent #27).

Schema 19 adds tenant-scoped sender identities and append-only application audit. A composite tenant/domain FK prevents foreign binding. Uniqueness is per immutable domain ID and exact canonical address (C collation); local-part case is preserved per ADR 0029. Retired domains remain tombstones, so a replacement registration never inherits an identity. A maximum of 1,000 retained senders per tenant is enforced by the store under the existing tenant-first lock; no deletion/rebinding operation. Pagination is bounded to 100. Enabled is administrative intent, not proof of dispatch eligibility.

The store locks/rechecks the active tenant and current actor using the existing protocol, then reads current non-retired domain state under lock. Creation and enable require current claimed/enabled/fresh domain and admission, with DB time and final SQL expiry predicate for writes. Disable is allowed after domain retirement; transitions increment version and audit atomically. Idempotent enable still checks domain eligibility; idempotent disable writes no audit. No database lock is held across external IO.

RLS is tenant-context defense in depth, not an untrusted SQL client boundary. Tenant role may select and insert identity fields, update only enabled/version, and append audit. Auth, DNS and signing roles get no table grants. See database-runtime.md for upgrade grants; production provisioning/acceptance still #7/#9/#10. No HTTP or DI registration, sender groups, API keys or dispatch in this increment. Later dispatch must re-evaluate current tenant, sender, proof, grants and handoff fence (#62).

Tests exercise the actual PostgreSQL migration, restricted role, concurrent duplicate, case-sensitive identity, audit/version, cross-tenant read/write denial, stale actor, expired proof and domain retirement/re-registration. CI tracked in #64.
