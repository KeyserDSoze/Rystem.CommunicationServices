# Public email submission and status API

Opt-in with `EmailPublicApi:Enabled=true`; administration and migrated tenant security must be initialized. Configure five distinct existing restricted database capabilities in the same schema using `ConnectionStrings:PostgresApiKeyIngress`, `PostgresApiKeyAuthentication`, `PostgresApiKeySendAuthorization`, `PostgresEmailOutbox`, and `PostgresOutboxStatus`. Each is validated before serving; never use the migration owner or admin runtime credential for these roles. HTTPS must be established by the host; forwarded headers are not trusted by the API.

`POST /api/email/messages`: exactly one Authorization: Bearer credential and Idempotency-Key header (1–128 canonical characters). JSON object with senderId (UUID), from, recipients (1–20 unique normalized addresses), subject and textBody. 64 KiB request limit and existing domain limits. Unknown or repeated JSON members rejected. No raw MIME, headers, HTML, attachments, tenant identity or client-supplied authorization. Admission/authentication runs before body reading. Current sender authorization and durable atomic quota/idempotency checks apply.

Responses: 202 with messageId, duplicate and relative Location for a new or exact duplicate enqueue; 400 malformed/insecure; 401 invalid bearer; 403 denied sender; 409 idempotency conflict or recipient suppressed (code only); 413 excessive body; 415 non-JSON; 429 rate limited, 503 capacity (Retry-After 60 seconds). No SMTP call in the endpoint.

`GET /api/email/messages/{id}`: same HTTPS and bearer admission. 200 with messageId, state, attemptCount, createdAt, completedAt, failure, temporaryBounces, hardBounces. State accepted_by_transport is not final delivery. Missing, foreign or inaccessible messages all 404. Responses are no-store. No body, recipients, sender, credential or tenant data in status. API remains disabled by default; deployment, trusted network ingress and end-to-end acceptance required.

Acceptance (#146, ADR 0118): hosted HTTPS API exercises real five-role PostgreSQL deployment, strict malformed/duplicate JSON and body bounds, invalid/foreign/revoked key, current sender authorization, suppression, exact idempotency, scoped metadata-only status, rate limit and disabled/misconfigured startup. Tests use synthetic data and do not send SMTP. UTF-8 and deferred JSON string decoding failures return 400.

See [container deployment preparation](container-deployment.md) for image targets and external configuration boundaries.

Acceptance (#148, ADR 0120): the existing isolated real Postfix hosted-dispatch lab now submits its successful message through the actual role-validated HTTPS public API, asserts pending status, runs the hosted fenced DKIM/SMTP dispatch, then verifies accepted_by_transport and an exact idempotent public replay after restart. Existing stale/suppressed message assertions and independent captured-wire signature verification remain. No production SMTP or deployment.
