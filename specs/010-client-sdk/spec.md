# Feature Specification: .NET client SDK

**Feature Directory**: `specs/010-client-sdk`
**Created**: 2026-12-24
**Status**: Draft. Not implemented. **Later: the whole feature comes after the MVP.**
**Input**: User-approved direction for Rystem's own REST API and client SDKs ([ADR 0250](../../adr/0250-expanded-email-platform-scope.md), [ADR 0252](../../adr/0252-in-house-mail-servers-and-platform-decisions.md)); product owner MVP priority of 2026-12-24

Items marked **Proposed default (review)** are implementable as written and can be changed by the product owner.

## Release Scope

None of this feature is part of the MVP. During the MVP, applications call the REST API, including templated send, directly using its OpenAPI description (001-FR-024). The MVP does not depend on the SDK, and the SDK changes no server contract.

| Slice | Stories | Needs from the server | Order |
| --- | --- | --- | --- |
| First release: inline and templated send, status, safe retries, package | US-010-01, US-010-02, US-010-05 | MVP send and status contract (001, 011) | 1 |
| Attachments | US-010-03 | Staged upload and attachment references (001, Later) | 2 |
| Webhook verification | US-010-04 | [Webhook request format](../003-events-webhooks/spec.md#webhook-request-format) (003); end-to-end acceptance needs 003 delivery | 3, independent of 2 |
| Mailbox API client | — | Mailbox API (008) | Deferred, not specified |

## User Scenarios & Testing

### User Story 1 — Send and follow a message (Priority: P1) [US-010-01]

As a .NET application developer, I want a typed client to send a message and read its status, so I do not build HTTP requests, parse errors or handle credentials myself.

**Why this priority**: The core of the SDK, usable against the MVP server.

**Independent Test**: Against an in-process service host with PostgreSQL, send text and HTML with To, Cc, Bcc and Reply-To, read the status, and provoke each documented error.

**Acceptance Scenarios**

1. **Given** a base address and API key, **when** a valid message is sent, **then** the client returns the message ID, whether it was a duplicate and the idempotency key used.
2. **Given** an accepted message, **when** its status is read, **then** state, attempts, timestamps, failure and bounce counts are typed, and `accepted_by_transport` is documented as not meaning delivery.
3. **Given** a refused request, **when** the client fails, **then** the exception carries the HTTP status, stable code and retry delay, and contains no key, address or body.
4. **Given** a server that returns a new state, failure or error value, **when** read by an older client, **then** it is reported as unknown with the raw value and does not throw a parsing error.
5. **Given** a published template, **when** sending its ID and variables, **then** the client returns the template version used, and a variable error names the variable without its value.

### User Story 2 — Retry without duplicate mail (Priority: P1) [US-010-02]

As a developer, I want transient failures retried safely, so that a lost response never causes a second message.

**Why this priority**: The server may commit and still fail to answer; retrying wrongly sends mail twice.

**Independent Test**: With a fault-injecting handler between client and host, lose the response after the server commits, return 429 and 503, time out and drop connections; assert exactly one message exists.

**Acceptance Scenarios**

1. **Given** a lost response after acceptance, **when** the client retries, **then** it sends the same key and byte-identical body and reports the original ID as duplicate.
2. **Given** `429` or `503` with `Retry-After`, **when** retrying, **then** the client waits at least that long, within the caller's deadline.
3. **Given** `400`, `401`, `403`, `409 idempotency_conflict`, `413`, `415` or `422`, **when** received, **then** no retry happens.
4. **Given** retries are exhausted or cancelled after a request was sent, **when** the client fails, **then** it says the message may have been accepted and exposes the key to reuse.
5. **Given** a status of `uncertain`, **when** read, **then** the client never resends by itself and documents that a new key may deliver twice.

### User Story 3 — Send files (Priority: P2) [US-010-03]

As a developer, I want to attach files from disk, memory or a stream and send in one call.

**Why this priority**: Hides the two-step upload protocol; depends on the post-MVP server capability.

**Independent Test**: Send several files including a large one against a host with content storage; interrupt an upload and restart the whole operation with the same message key; verify one message with exact bytes.

**Acceptance Scenarios**

1. **Given** attachments, **when** sending, **then** the client computes length and digest, uploads each file without buffering it whole, then sends the references in order.
2. **Given** a failure part way, **when** the operation is repeated with the same message key and files, **then** finished uploads are reused and no second message is created.
3. **Given** infected, oversized or disallowed content, or an unavailable scanner, **when** uploading, **then** the error names the attachment by position and nothing is sent.
4. **Given** `upload_unavailable` for a reference the client just created, **when** sending, **then** the client uploads again once and retries with the same message key.

### User Story 4 — Verify webhooks (Priority: P2) [US-010-04]

As a developer receiving delivery events, I want one helper to verify authenticity and freshness before I process them.

**Why this priority**: Signature checks written by hand are a common security mistake. The format is owned and already specified by feature 003.

**Independent Test**: Run the published test vector of feature 003, plus tampered body, header, timestamp and key cases.

**Acceptance Scenarios**

1. **Given** raw body bytes, headers and the current secrets, **when** the signature is valid and fresh, **then** a typed event with its unique ID is returned.
2. **Given** a tampered, stale, malformed, missing or repeated header, wrong secret or body `id` different from `webhook-id`, **when** verified, **then** verification fails without revealing which part matched.
3. **Given** a rotation with two active secrets, **when** either signed the request, **then** it verifies.
4. **Given** an unknown event type with a valid signature, **when** verified, **then** it is returned as unknown.

### User Story 5 — Install a trustworthy package (Priority: P2) [US-010-05]

As a developer, I want a versioned NuGet package with documentation and debuggable sources.

**Independent Test**: Pack, install into a new project from a local feed, compile the README sample and run it against a test host.

**Acceptance Scenarios**

1. **Given** a release build, **when** packed, **then** the package has XML documentation, README, license expression, SourceLink and a symbol package.
2. **Given** a change to the public surface, **when** tests run, **then** they fail until the change is deliberately approved.

### Edge Cases

- HTTP base address, redirect responses, invalid or revoked key, key rotation while running.
- Non-seekable stream, a file that changes between hashing and upload, empty file, very large file, duplicate files.
- Cancellation during upload, send or backoff; `HttpClient` timeout versus caller cancellation.
- Non-JSON error bodies from a proxy (HTML 502/413), unknown JSON members, oversized responses.
- More than 30 requests per minute from one address (a message with many attachments) returning 429.
- Server without attachment support: `404` on upload or `400`/`422` on send.
- Clock skew during webhook verification.

## Requirements

### Functional Requirements

- **010-FR-001**: The SDK MUST provide send and status operations matching the public API contract of feature 001, including text, HTML, To, Cc, Bcc and Reply-To, and the templated form of feature 011.
- **010-FR-002**: The SDK MUST authenticate with the API key, require HTTPS, not follow redirects, and never write the key, addresses, content or file names to logs, exception messages or `ToString()`.
- **010-FR-003**: Every send MUST carry an idempotency key fixed before the first attempt: the caller's, or a random one generated once per operation and returned in results and exceptions. **Proposed default (review).**
- **010-FR-004**: All retries of one operation MUST use the same key and byte-identical request content.
- **010-FR-005**: Retries MUST apply only to network failures, timeouts, `408`, `429`, `500`, `502`, `503`, `504` and `409 upload_in_progress`, honoring `Retry-After`, with exponential backoff and jitter, at most 4 attempts and a configurable overall deadline. **Proposed default (review).**
- **010-FR-006**: Failures MUST be typed, preserve stable server codes, state whether the operation may have been accepted, and tolerate unknown values.
- **010-FR-007**: The SDK MUST NOT resend a message because of its delivery status.
- **010-FR-008**: Attachment sending MUST stream content, compute SHA-256, derive each upload key deterministically from the message key and position, and bound upload concurrency (default 2). **Proposed default (review).**
- **010-FR-009**: Attachment sources MUST be re-readable (file, bytes or stream factory); a single-use stream MUST be refused rather than buffered without limit.
- **010-FR-010**: The webhook helper MUST implement the verification steps of feature 003 (`webhook-id`, `webhook-timestamp`, `webhook-signature`, `v1` HMAC-SHA256 over raw bytes, `whsec_` secrets, 300 s default tolerance, constant-time comparison, body `id` equals `webhook-id`), accept multiple secrets and expose the event ID for deduplication by the caller.
- **010-FR-011**: The client MUST be thread-safe, support cancellation on every operation and integrate with `IHttpClientFactory` and dependency injection.
- **010-FR-012**: The package MUST follow semantic versioning, with `0.x` while server contracts may change, and state the server capabilities each version needs.
- **010-FR-013**: The SDK MUST NOT reference server assemblies; wire types are its own and verified against the server's OpenAPI description and a running host.

- **010-FR-014**: A message MUST carry either inline content or a template reference (ID, optional version, JSON variables), never both; the receipt exposes the used template version and errors expose the variable name. Variables follow the same privacy rules as content.

### Key Entities

- **Client options**: Base address, API key provider, timeouts, retry limits, upload concurrency.
- **Email message**: Sender ID, From, address lists, either subject and bodies or a template reference, attachments and optional idempotency key.
- **Send receipt**: Message ID, duplicate flag, idempotency key.
- **Message status**: Typed metadata returned by the status route.
- **Webhook event**: Verified event ID, type, time and payload defined by feature 003.

## Success Criteria

- **010-SC-001**: A developer sends a first message with no more than 10 lines of code beyond configuration.
- **010-SC-002**: Fault-injection tests of lost responses, throttling and outages create exactly one message per operation.
- **010-SC-003**: Contract tests against a real host pass for every operation and documented error.
- **010-SC-004**: Sending a 50 MiB attachment set adds less than 16 MiB of live managed memory in the client. **Proposed default (review).**
- **010-SC-005**: The feature 003 test vector verifies with either secret and every tampered variant fails.
- **010-SC-006**: The package installs into an empty project from a local feed and the README sample runs.

## Proposed Defaults (review)

| Topic | Default |
| --- | --- |
| Package ID and namespace | `Rystem.CommunicationServices.Client` |
| Target framework | `net10.0` (current long-term support, also usable from .NET 11) |
| Dependencies | `Microsoft.Extensions.Http` only; no third-party resilience library |
| Idempotency key | Optional from the caller, otherwise generated once per operation |
| Retry | 4 attempts, about 1/2/4 s with jitter, `Retry-After` up to 120 s, 5 minute overall deadline for sends without attachments |
| Per-request timeout | 30 s; uploads scale with size up to 5 minutes |

## Assumptions and Boundaries

- Only the public API. No administration operations (domains, senders, keys, templates): the portal and admin API cover them with session authentication.
- The `unsubscribe` send option (feature 002) is added when the public API description publishes it.
- No ACS SDK compatibility. No other languages in this feature.
- No MIME building, DKIM, SMTP, templating or client-side queue or persistence: a durable application stores its own idempotency key before calling.
- Attachments, webhooks and mailbox access wait for features 001 (Later), 003 and 008. Template rendering happens only on the server.

## Existing Behavior and Gap

- No SDK, client project or package exists: `Rystem.CommunicationServices.slnx` lists only backend and test projects, and `Directory.Build.props` sets `net11.0` for all of them.
- [`docs/public-email-api.md`](../../docs/public-email-api.md) and `src/backend/Applications/Email/PublicEmailEndpoints.cs` define `POST /api/email/messages` and `GET /api/email/messages/{id}`, the `Idempotency-Key` header, states, failures and the 409 codes. Several errors (400, 403, 413, 429, 503) have no body today, so the client maps them by status.
- `src/backend/Applications/Email/PublicEmailRequestBudget.cs` returns 503 on saturation or deadline and documents that the transaction may already have committed.
- Credential format: `src/backend/Domains/Email/ApiKeyCredential.cs`.
- Idempotency is scoped to tenant and API key ([ADR 0042](../../adr/0042-durable-outbox-enqueue.md)) and kept until the message is deleted, 90 days after it finishes ([ADR 0047](../../adr/0047-outbox-retention.md)). Reusing a key after that creates a new message, and rotating the API key starts a new key space.
- No webhook delivery exists. The signature format and payload are specified, not implemented, in [feature 003](../003-events-webhooks/spec.md#webhook-request-format).

## Verification

| Story | Evidence |
| --- | --- |
| US-010-01 | `tests/sdk/Client.Tests/` unit and host contract tests |
| US-010-02 | Fault-injection tests against a real host |
| US-010-03 | Upload and attachment contract and memory tests |
| US-010-04 | Feature 003 vectors and tamper tests |
| US-010-05 | Public API snapshot, pack and local-feed install test |

See [implementation plan](plan.md) and [tasks](tasks.md). Record evidence in `specs/evidenze.md`.
