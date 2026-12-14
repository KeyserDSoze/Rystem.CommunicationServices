# ADR 0117 — Opt-in public email API

Status: accepted (#145, parent #5).

Expose only POST /api/email/messages and scoped GET /api/email/messages/{id} when explicitly enabled. Reuse existing ingress/authentication, sender authorization, outbox and status stores, each validated against its dedicated restricted role before startup. Require initialized administration/tenant security, HTTPS, direct peer and single Bearer header. Never authenticate admin cookies for public email routes. Ingress admission before reading request body; explicit independent 64 KiB stream bound and strict JSON object with duplicate/unknown fields rejected. Idempotency-Key required, domain validation and atomic persistence unchanged. Return 202 only for committed enqueue or exact duplicate, metadata-only status, generic errors; transport acceptance is not final delivery. No new schema, SMTP, forwarded-header trust or public signing. Disabled by default; hosted acceptance and deployment remain follow-ups.
