# ADR 0048 — Recipient suppression administration HTTP

Status: accepted (#82, parent #5).

Expose tenant-ready administrator endpoints POST /api/admin/email/suppressions (add) and POST /api/admin/email/suppressions/list (read-only pagination). Both use the existing authentication, first-password-change policy, antiforgery, HTTPS and no-store handling. The actor/tenant/version come solely from server claims; the store rechecks current actor and tenant inside the transaction. Strict DTOs reject unknown fields. Use POST for listing because a cursor is a personal email address: do not put it in a URL/access log. Request/response DTO ToString redacted; disable body capture and parameter logging. No public API-key access.

Add is idempotent and returns 204, invalid input 400, forbidden 403, capacity 409. It never replaces the source or timestamp. List accepts nullable after and limit (default 50, maximum 100); exact canonical lowercase address order, exclusive cursor. Return entries and nextAfter (null for incomplete page); full page can have an empty successor. Explicit authorized DTO contains address, creation timestamp, source manual or hard_bounce, and nullable administrator UUID; do not expose internal message correlation or arbitrary diagnostics. No removal or tenant hold release; those require a separate audited remediation policy. Schema 32 unchanged, only suppression add/list function grants to scoped tenant role. No direct table grant.

Real PostgreSQL HTTP tests cover ready policy, CSRF, unknown fields, canonical normalization, duplicate, pagination, cross-tenant separation and restricted production role. No hosted maintenance, DSN or actual send registration. CI tracked in #82.
