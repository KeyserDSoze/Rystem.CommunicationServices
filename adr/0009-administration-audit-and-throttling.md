# ADR 0009 — Administrative audit, organization rename and source throttling

Status: accepted (#22, parent #21).

Migration 007 extends the existing audit action constraints. Bootstrap creation writes administrator.bootstrapped in its original transaction. Password replacement records administrator.password_changed in the same SQL statement and transaction as the versioned update. Failed or stale updates generate no successful-change event. Existing records from before migration 007 are not backfilled: their historical events are unknown.

The tenant audit feed combines administrator_audit and organization_audit under transaction-local RLS, with an explicit tenant predicate derived from the session. Events contain IDs, action and timestamp, not credentials, hashes, session tokens or organization names. Results are ordered newest first, then UUID descending, bounded to 1–100 entries (default 50). No cross-tenant platform-wide feed is provided. Retention and historical pagination remain open.

An administrator after first access can rename their current organization. The operation validates the name, requires CSRF and rechecks actor tenant, ID, version, enabled and first-access status in the transaction. It locks the tenant before the actor, matching the membership lock order. A changed name and organization.renamed audit event commit atomically; identical names are idempotent. The tenant role requires INSERT on organization_audit in addition to prior grants.

Before account lookup and password hashing, login reserves a persistent source bucket: 20 attempts per fixed minute per direct connection peer, in addition to the existing five attempts per minute per account/unknown bucket. IPv4-mapped addresses are normalized and hashed into bucket keys; this is pseudonymization, not anonymity. Missing peer addresses share an unknown bucket. Client-supplied forwarding headers are ignored. Cleanup removes up to 100 buckets older than one day per reservation. Fixed windows permit bursts around boundaries; shared NATs and reverse proxies share a limit until trusted proxy configuration is implemented. Distributed attacks, rate-limit denial of service and ingress protection remain operational concerns.

Tenant suspension/reactivation (including future API key and outbound delivery semantics), audit retention and deployment verification remain #21. No production release yet.

Update (#23): ADR 0010 implements suspension/reactivation and its audit events. Retention and deployment verification remain #24.
