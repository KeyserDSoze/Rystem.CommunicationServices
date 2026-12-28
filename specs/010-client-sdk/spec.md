# Feature Specification: .NET client SDK

**Feature Directory**: `specs/010-client-sdk`
**Created**: 2026-12-24
**Status**: Implemented on 2026-12-28 as `Rystem.CommunicationServices.Client` 0.1.0 (US-010-01 to 05) and verified locally. **Not published**: the license is not chosen (OQ-028). Not tried against a deployed service. It is not part of the MVP.
**Input**: User-approved direction for Rystem's own REST API and client SDKs ([ADR 0250](../../adr/0250-expanded-email-platform-scope.md), [ADR 0252](../../adr/0252-in-house-mail-servers-and-platform-decisions.md)); product owner MVP priority of 2026-12-24

Items marked **Proposed default (review)** are implementable as written and can be changed by the product owner.

## Release Scope

The SDK is not part of the MVP: the MVP does not depend on it, and applications may call the REST API directly using its OpenAPI description (001-FR-024). The SDK changed no server contract. The server delivered what every slice needs, so all of them are in 0.1.0.

| Slice | Stories | Server contract used | State |
| --- | --- | --- | --- |
| Inline and templated send, status, events, safe retries, package | US-010-01, US-010-02, US-010-05 | Send, status and events routes of the public API (001, 002 unsubscribe, 003, 011) | Implemented |
| Attachments | US-010-03 | Staged upload and attachment references (001, [ADR 0282](../../adr/0282-attachments.md)) | Implemented |
| Webhook verification | US-010-04 | [Webhook request format](../003-events-webhooks/spec.md#webhook-request-format) (003) | Implemented against the vector and the server's signer; no delivery from a deployed service received |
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
6. **Given** an accepted message, **when** its events are read, **then** they are typed, oldest first, with the cursor of the next page.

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
5. **Given** `attachment_scan_required`, **when** sending, **then** the client uploads once more as new files, so that they are checked, and retries with the same message key.
6. **Given** a file uploaded on its own, **when** messages name it, **then** nothing is uploaded again; it can be read and deleted, and deleting one the service has cleaned up is not an error.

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

1. **Given** a release build, **when** packed, **then** the package has XML documentation, README, a license file (saying that no license is granted until OQ-028 is settled), SourceLink and a symbol package.
2. **Given** a change to the public surface, **when** tests run, **then** they fail until the change is deliberately approved.

### Edge Cases

- HTTP base address, redirect responses, invalid or revoked key, key rotation while running.
- Non-seekable stream, a file that changes between hashing and upload, empty file, very large file, duplicate files.
- Cancellation during upload, send or backoff; `HttpClient` timeout versus caller cancellation.
- Non-JSON error bodies from a proxy (HTML 502/413), unknown JSON members, oversized responses.
- More than 30 requests per minute from one address (a message with many attachments) returning 429.
- Server without attachments: `422 attachments_disabled` on upload, or `404` from a server older than the upload route.
- A handler of the caller that rewrites the request address is not a followed redirect.
- A resilience handler added to every client of the application; another layer that sends a request again or throws its own exceptions.
- Lists and variables of a message reused while its files are still being uploaded.
- Many sends with attachments at once: more than the key may upload at once, and more files than it may keep unused.
- A file that arrives more slowly than the service takes, refused while it is still being sent.
- A sender address with an international domain.
- Clock skew during webhook verification.

## Requirements

### Functional Requirements

- **010-FR-001**: The SDK MUST provide send, status and events operations matching the public API contract of features 001 and 003, including text, HTML, To, Cc, Bcc, Reply-To, the unsubscribe option of feature 002, attachments, and the templated form of feature 011.
- **010-FR-002**: The SDK MUST authenticate with the API key, require HTTPS, not follow redirects, and never write the key, addresses, content or file names to logs, exception messages or `ToString()`.
- **010-FR-003**: Every send MUST carry an idempotency key fixed before the first attempt: the caller's, or a random one generated once per operation and returned in results and exceptions. **Proposed default (review).**
- **010-FR-004**: All retries of one operation MUST use the same key and byte-identical request content, taken from the message as it was when the send was called.
- **010-FR-005**: Retries MUST apply only to network failures, timeouts, unreadable successful answers, `408`, `429`, `500`, `502`, `503`, `504` and `409 upload_in_progress`, honoring `Retry-After`, with exponential backoff and jitter, at most 4 attempts and a configurable overall deadline. `upload_too_slow` and `storage_capacity_exceeded` MUST be attempted at most once more. A `Retry-After` longer than the accepted one, or one that reaches past the deadline, MUST end the operation at once. **Proposed default (review).**
- **010-FR-006**: Failures MUST be typed, preserve stable server codes, state whether the operation may have been accepted, and tolerate unknown values. A cancelled send or upload MUST say the same and carry its key. No handler the application adds may make a send report that nothing was accepted when something may have been.
- **010-FR-007**: The SDK MUST NOT resend a message because of its delivery status.
- **010-FR-008**: Attachment sending MUST stream content, compute SHA-256, derive each upload key deterministically from the message key and position, and bound both the uploads in progress and the sends with files over all calls of a client (at most 2, what the service takes from one API key). **Proposed default (review).**
- **010-FR-009**: Attachment sources MUST be re-readable (file, bytes or stream factory); a single-use stream MUST be refused rather than buffered without limit.
- **010-FR-010**: The webhook helper MUST implement the verification steps of feature 003 (`webhook-id`, `webhook-timestamp`, `webhook-signature`, `v1` HMAC-SHA256 over raw bytes, `whsec_` secrets, 300 s default tolerance, constant-time comparison, body `id` equals `webhook-id`), accept multiple secrets and expose the event ID for deduplication by the caller.
- **010-FR-011**: The client MUST be thread-safe, support cancellation on every operation and integrate with `IHttpClientFactory` and dependency injection.
- **010-FR-012**: The package MUST follow semantic versioning, with `0.x` while server contracts may change, and state the server capabilities each version needs.
- **010-FR-013**: The SDK MUST NOT reference server assemblies; wire types are its own and verified against the server's OpenAPI description and a running host.

- **010-FR-015**: Uploading, reading and deleting a staged upload MUST also be available on their own, and a message MUST be able to name such an upload.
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
| Retry | 4 attempts, about 1/2/4 s with jitter, `Retry-After` up to 120 s, 5 minute deadline for each call (the send, a status read, one upload) |
| Per-request timeout | 30 s; an upload has 30 s plus its bytes at 64 KiB/s, at most 5 minutes |
| Attachments per message | 20 (the published `maxItems`); sizes and lower counts are the server's to judge |
| Uploads at once | 2 in one client, configurable down to 1; after a `429` without a code or `upload_concurrency_limit`, about 5, 10 and 20 s |

## Assumptions and Boundaries

- Only the public API. No administration operations (domains, senders, keys, templates): the portal and admin API cover them with session authentication.
- No ACS SDK compatibility. No other languages in this feature.
- No MIME building, DKIM, SMTP, templating or client-side queue or persistence: a durable application stores its own idempotency key before calling.
- Mailbox access waits for feature 008. Template rendering happens only on the server.

## Existing Behavior

- Library: `src/sdk/Rystem.CommunicationServices.Client` (`net10.0`, only `Microsoft.Extensions.Http`, no server reference). Tests: `tests/sdk/Client.Tests`, against a scripted server and against the real service with PostgreSQL. Package check: `tools/sdk/check-package.sh`, run in the `backend` job of CI. Guide: [docs/dotnet-sdk.md](../../docs/dotnet-sdk.md). Decisions: [ADR 0293](../../adr/0293-dotnet-client-sdk.md).
- Server routes used: `POST /api/email/messages`, `GET /api/email/messages/{id}` and `.../events`, `POST /api/email/uploads`, `GET` and `DELETE /api/email/uploads/{id}` (`PublicEmailEndpoints.cs`, `UploadEndpoints.cs`, described by `openapi/email-v1.json` 1.0).
- Idempotency is scoped to tenant and API key ([ADR 0042](../../adr/0042-durable-outbox-enqueue.md)) and kept until the message is deleted, 90 days after it finishes ([ADR 0047](../../adr/0047-outbox-retention.md)). Reusing a key after that creates a new message, and rotating the API key starts a new key space. A send with attachments is recognized by the description of the files, not by their upload IDs.
- Every request from one source address counts against 30 a minute, uploads included. An API key may upload 2 files at once and its organization 4, and keeps at most 100 files or 512 MiB that no message has used. The shipped edge limits each route by address and in all, and answers `429` or `503` without a code and with `Retry-After: 5`.
- The registration removes `Microsoft.Extensions.Http.Resilience` handlers from the client and turns automatic redirects off; the public constructors take options, or a handler and options.

### What the service answers

Every code the public routes used by the SDK can answer. A code the client does not know is `Unknown` with its text; a body without a code, or not JSON (a proxy), is judged by the status.

| Status | `code` (other members) | Routes | Retried |
| --- | --- | --- | --- |
| 400 | none: invalid request, header or query, insecure transport or proxy address | all | no |
| 400 | `invalid_unsubscribe` | send | no |
| 400 | `invalid_template_variables`, `missing_template_variable` (`variable`), `invalid_template_variable` (`variable`), `template_rendered_too_large`, `template_rendered_empty`, `invalid_rendered_subject` | templated send | no |
| 400 | `content_mismatch` | upload | no |
| 401 | none: missing, invalid, revoked or expired key | all | no |
| 403 | none: the key may not send from this sender | send, upload | no |
| 403 | `sending_paused`, `subscription_inactive`, `service_archived`, `template_unavailable` | send | no |
| 404 | none: unknown, or of another key; also a route that is not enabled | status, events, upload read and delete | no |
| 409 | `idempotency_conflict` | send, upload | no |
| 409 | `recipient_suppressed`, `recipient_unsubscribed`, `unsubscribe_unavailable`, `transport_not_configured`, `sender_domain_not_ready` | send | no |
| 409 | `upload_unavailable` | send, upload | a send uploads again once |
| 409 | `attachment_scan_required` | send | the send uploads again once |
| 408 | `upload_too_slow`, the connection closes; often seen only as a broken connection, which is retried as one | upload | once more |
| 409 | `upload_in_progress` | upload | yes |
| 411 | none: no `Content-Length` | upload | no |
| 413 | none: request over 64 KiB | send | no |
| 413 | `attachment_limit_exceeded` | upload | no |
| 415 | none: not JSON | send | no |
| 415 | `unsupported_media_type` | upload | no |
| 422 | `too_many_recipients` (`maximum`), `content_rejected`, `attachment_limit_exceeded` | send | no |
| 422 | `attachments_disabled` | send, upload, upload read and delete | no |
| 422 | `malware_detected` | upload | no |
| 429 + `Retry-After` | `sending_limit_reached` (`window`, `retryAfterSeconds`) | send | if the wait is accepted |
| 429 + `Retry-After: 5` | `upload_concurrency_limit` | upload | yes, after about 5, 10 and 20 s |
| 429 + `Retry-After: 5` | none: refused by the public edge | all | yes |
| 429 + `Retry-After: 60` | none: request rate of the source, key or organization | all | yes |
| 500 | none | all | yes |
| 503 + `Retry-After: 60` | `content_check_unavailable` | send | yes |
| 503 + `Retry-After: 60` | `scanner_unavailable`, `content_storage_unavailable` | upload | yes |
| 503 + `Retry-After: 60` | `storage_capacity_exceeded` | upload | once more |
| 503 + `Retry-After` 1, 5 or 60 | none: busy, deadline, fault (the message may be committed), queue full, bounce hold or the edge | all | yes |

## Verification

| Story | Evidence |
| --- | --- |
| US-010-01 | `RequestTests`, `ResponseTests`, `HostContractTests`, `RedirectTests` |
| US-010-02 | `RetryTests`, `HostFaultTests`, `PipelineTests` |
| US-010-03 | `UploadTests`, `MemoryTests`, `AttachmentHostTests`, `UploadLimitHostTests` |
| US-010-04 | `WebhookTests` (vector, tampering, the server's signer), `WebhookSampleTests` (the README sample) |
| US-010-05 | `PublicApiTests`, `PackageSampleTests` through `tools/sdk/check-package.sh` |

Open: a send, an attachment set and webhooks through a deployed service behind its real edge (T030, T031), and publication (T032).

See [implementation plan](plan.md) and [tasks](tasks.md). Evidence is in `specs/evidenze.md`.
