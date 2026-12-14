# Public email submission and status API

Opt-in with `EmailPublicApi:Enabled=true`; administration and migrated tenant security must be initialized. Configure five distinct existing restricted database capabilities in the same schema using `ConnectionStrings:PostgresApiKeyIngress`, `PostgresApiKeyAuthentication`, `PostgresApiKeySendAuthorization`, `PostgresEmailOutbox`, and `PostgresOutboxStatus`. Each is validated before serving; never use the migration owner or admin runtime credential for these roles. HTTPS must be established by the host; forwarded headers are not trusted by the API.

`POST /api/email/messages`: exactly one Authorization: Bearer credential and Idempotency-Key header (1–128 canonical characters). JSON object with senderId (UUID), from, recipients (1–20 unique normalized addresses), subject and textBody. 64 KiB request limit and existing domain limits. Unknown or repeated JSON members rejected. No raw MIME, headers, HTML, attachments, tenant identity or client-supplied authorization. Admission/authentication runs before body reading. Current sender authorization and durable atomic quota/idempotency checks apply.

Responses: 202 with messageId, duplicate and relative Location for a new or exact duplicate enqueue; 400 malformed/insecure; 401 invalid bearer; 403 denied sender; 409 idempotency conflict or recipient suppressed (code only); 413 excessive body; 415 non-JSON; 429 rate limited, 503 capacity (Retry-After 60 seconds). No SMTP call in the endpoint.

`GET /api/email/messages/{id}`: same HTTPS and bearer admission. 200 with messageId, state, attemptCount, createdAt, completedAt, failure, temporaryBounces, hardBounces. State accepted_by_transport is not final delivery. Missing, foreign or inaccessible messages all 404. Responses are no-store. No body, recipients, sender, credential or tenant data in status. API remains disabled by default; deployment, trusted network ingress and end-to-end acceptance required.

Acceptance (#146, ADR 0118): hosted HTTPS API exercises real five-role PostgreSQL deployment, strict malformed/duplicate JSON and body bounds, invalid/foreign/revoked key, current sender authorization, suppression, exact idempotency, scoped metadata-only status, rate limit and disabled/misconfigured startup. Tests use synthetic data and do not send SMTP. UTF-8 and deferred JSON string decoding failures return 400.

See [container deployment preparation](container-deployment.md) for image targets and external configuration boundaries.

Acceptance (#148, ADR 0120): the existing isolated real Postfix hosted-dispatch lab now submits its successful message through the actual role-validated HTTPS public API, asserts pending status, runs the hosted fenced DKIM/SMTP dispatch, then verifies accepted_by_transport and an exact idempotent public replay after restart. Existing stale/suppressed message assertions and independent captured-wire signature verification remain. No production SMTP or deployment.

### Explicit single trusted proxy (#158)

By default forwarding headers remain ignored. Optionally set `EmailPublicApi__TrustedProxyAddress` to one canonical IP address of the immediate, independently secured reverse proxy. Only an HTTPS request from that exact peer may supply a single canonical `X-Forwarded-For` IP (no chains, ports, zone IDs or mapped addresses); missing or malformed input returns 400 before authentication. Direct clients cannot change their admission bucket using headers. TLS scheme, Host and connection identity never change; administrative endpoints do not use this option. Isolate the backend from untrusted access through the proxy address; overwrite rather than append forwarding headers. No general forwarded-header middleware.

### Local request work bound (#161)

Each application process accepts at most 32 concurrent public email API operations; excess requests return no-store 503 with Retry-After: 1 before database admission or body reading. Each accepted operation receives a linked cooperative 20-second deadline. A locally canceled operation returns 503; client disconnect cancellation propagates. Work that ignores cancellation retains its slot until completion. This is separate from durable per-peer and per-key quotas, not a distributed concurrency limit. On 503 or connection loss, retry submission with the exact same idempotency key and payload; a prior transaction may already have committed. Keep upstream limits and do not assume cancellation rolls back committed work.

### Aggregate operational telemetry (#165)

The `Rystem.CommunicationServices.PublicEmail` .NET Meter exposes request count (`rystem.email.api.requests`), active work (`rystem.email.api.active`) and duration in seconds (`rystem.email.api.duration`). The only tags are fixed `operation` (`submission`, `status`) and bounded `outcome` categories; active work has operation only. No path, message ID, IP, tenant, key, credential, payload or exception detail. Unexpected operation failures return generic no-store 503 with Retry-After; client cancellation propagates. A transaction might already be committed: retry with identical idempotency key and payload. Configure an independently secured telemetry collector if required; no public metrics endpoint, persistent metrics or exporter is installed. Other framework logging must be separately reviewed before production.
