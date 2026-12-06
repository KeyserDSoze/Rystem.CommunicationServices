# ADR 0032 — Sender and group administration HTTP boundary

Status: accepted (#66, parent #27).

Expose explicit DTOs under /api/admin/email/senders and /api/admin/email/sender-groups. Reuse ready-admin policy, authenticated claim-derived actor, CSRF filter on every mutation and existing transport/cache policy. Delegate to the internal business ports implemented by scoped PostgreSQL stores; no direct SQL in the host. Store transactions recheck actor and tenant. Required booleans/versions use nullable binding to reject omitted values instead of implicit false or zero. Group mutations return current version and membership for optimistic concurrency. No client-supplied tenant selection, signing, dispatch or API-key capability. No schema change.

Production tenant role needs schema 19/20 grants; auth role receives none. HTTP tests use real PostgreSQL, fake DNS only, include restricted production-role flow and session/CSRF/cross-tenant/state denial. See docs/sender-administration.md. CI evidence tracked in #66.
