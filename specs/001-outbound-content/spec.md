# Feature Specification: Outbound HTML and attachments

**Feature Directory**: `specs/001-outbound-content`
**Created**: 2026-12-23
**Status**: Partial implementation — HTML content is implemented under ADR 0251; attachment design decisions remain open
**Input**: User-approved scope to support HTML and attachments in the Rystem email API

## User Scenarios & Testing

### User Story 1 — Submit rich outbound content (Priority: P1) [US-001-01]

As an authorized tenant application, I want to submit plain-text and/or HTML content so recipients can receive a readable message in text and HTML-capable clients.

**Why this priority**: Rich content is a core capability in the agreed email scope and is needed before the service can cover the agreed email use cases.

**Independent Test**: Submit an authorized message through the public API, inspect the persisted outbox result and captured MIME, and verify the content parts and exact idempotent replay without sending to a real recipient.

**Acceptance Scenarios**

1. **Given** an authorized sender and valid content, **when** a message is accepted, **then** the durable message and MIME preserve the submitted text/HTML semantics and status still distinguishes transport acceptance from final delivery.
2. **Given** the same tenant/key/payload is submitted again, **when** the idempotency key is replayed, **then** the original message ID is returned and no second transport attempt is created.
3. **Given** a used idempotency key and any changed content, **when** the message is replayed, **then** the API returns a conflict and does not enqueue a second message.
4. **Given** malformed, empty or over-limit content, **when** it is submitted, **then** the request is rejected before durable enqueue and payload is not logged.

### User Story 2 — Deliver attachments safely (Priority: P1) [US-001-02]

As an authorized tenant application, I want to attach files to an outbound message so recipients can receive the associated documents.

**Why this priority**: Attachments are explicitly in the agreed product scope, but they add durable storage, scanning, data lifecycle and resource-exhaustion risks that plain text does not have.

**Independent Test**: In an isolated integration environment, submit a synthetic attachment, restart the worker, verify exact MIME bytes and metadata, exercise duplicate/conflicting idempotency, and prove that rejection or storage/scanning failure never causes an unsafe or duplicate handoff.

**Acceptance Scenarios**

1. **Given** a valid authorized message with staged attachments within that tenant's approved policy, **when** it is durably accepted, **then** attachment bytes and safe metadata survive worker restart and are composed into MIME without payload exposure in logs.
2. **Given** a malformed or disallowed attachment, **when** it is submitted, **then** the API denies enqueue with a stable error and no partial message/attachment reference remains.
3. **Given** storage or a scanner required by that tenant's policy is unavailable, **when** a message with an attachment is submitted, **then** the system follows the approved deny/hold behavior and never silently bypasses the selected scan policy.
4. **Given** content reaches its configured retention deadline, **when** maintenance runs, **then** database and object-store lifecycle follow the approved deletion and backup policy without breaking status/idempotency guarantees.

### Edge Cases

- Neither text nor HTML is supplied; both are empty; one is valid while the other contains invalid Unicode or prohibited controls.
- Duplicate JSON properties, unknown properties, malformed/expired upload references, cross-tenant or unauthorized-sender references, unsupported media types and unsafe filenames.
- Boundary values for attachment count, individual size, total size, encoded request size and generated MIME size.
- Concurrent exact retries, conflicting retries, revocation/suppression after enqueue, worker restart and ambiguous SMTP handoff.
- Object-store outage, scanner outage/timeout, partial object creation, orphan cleanup, malware detection and retention races.
- HTML containing active content or remote references; content must not be interpreted by the API or administrative UI.

HTML is opaque content and is not sanitized by the service. It is not executed or rendered by API/admin code; any future UI must safely encode it.

## Requirements

### Functional Requirements

- **001-FR-001**: The API MUST support plain-text and HTML message content, with at least one non-empty content alternative.
- **001-FR-002**: The MIME composer MUST represent submitted content using standards-compliant text/HTML MIME parts and MUST preserve the existing server-owned envelope, date, Message-ID and DKIM-signing boundaries.
- **001-FR-003**: The service MUST support staged attachment uploads and reference only authorized, unexpired uploads from the same tenant and authorized sender/application scope when submitting an email.
- **001-FR-004**: Attachment count, per-file size and total size MUST be bounded by platform safeguards and configurable tenant/message limits. Exact limits are an open decision.
- **001-FR-005**: The service MUST persist the complete content needed for dispatch before returning acceptance; worker restart MUST NOT lose accepted content.
- **001-FR-006**: The idempotency fingerprint MUST cover all semantically relevant content, attachment order, names/types and bytes (or collision-resistant content digests), and exact replay/conflict behavior MUST remain atomic.
- **001-FR-007**: Any rejection before durable enqueue MUST leave no dispatchable message or dangling attachment reference.
- **001-FR-008**: Attachment content MUST be treated as untrusted. The service MUST enforce the tenant-configured malware-scanning policy and MUST NOT silently bypass scanning when that policy requires it.
- **001-FR-009**: Content and attachment storage MUST have explicit tenant scope, encryption/key custody, access control, retention, deletion, backup and restore behavior.
- **001-FR-010**: Logs, telemetry, errors and ordinary message-status responses MUST NOT expose message bodies, attachment bytes or secrets.
- **001-FR-011**: Existing plain-text clients, current sender authorization, suppression, quotas, tenant isolation and status semantics MUST remain compatible unless a versioned API change is approved.

### Key Entities

- **Message content**: Authorized text and/or HTML alternatives plus immutable message metadata.
- **Staged attachment**: Tenant-owned bounded bytes and validated display filename/media type, with an expiring upload reference, integrity digest and scan disposition.
- **Outbox message**: Existing durable message identity, authorization fence, idempotency namespace, delivery state and retention lifecycle.
- **Content policy**: Tenant/platform limits and required scanning behavior; exact policy remains an open decision.

## Success Criteria

- **001-SC-001**: Valid plain-text, HTML, and combined-content contract tests pass and produce independently parseable MIME with expected parts.
- **001-SC-002**: Exact retries return one message identity; payload changes conflict; tests cover changed HTML, attachment metadata, order and bytes.
- **001-SC-003**: Invalid, oversized, unscanned or unavailable-storage attachment cases cannot reach transport.
- **001-SC-004**: A worker restart after durable acceptance preserves the exact attachment content or fails safely without duplicate delivery.
- **001-SC-005**: Existing text-only API contract and all applicable regression tests pass.
- **001-SC-006**: Storage lifecycle and hosted acceptance evidence are recorded before attachment sending is enabled in a production deployment.

## Assumptions and Boundaries

- This feature expands the existing Rystem REST API; ACS API/SDK compatibility is not required.
- Current plain-text submissions must continue to work.
- Arbitrary raw MIME and caller-controlled transport headers remain out of scope.
- This feature does not select a tenant transport; relay/direct-MX routing is tracked in planned feature 002.
- Staged upload is selected. Upload authorization/lifecycle, tenant-configured bounds, scanning policy, storage details and retention remain subject to the [open decisions](../questioni-aperte.md).
- No attachment capability is considered enabled for production until its required security and operational gates are satisfied.

## Existing Behavior and Gap

- [`docs/public-email-api.md`](../../docs/public-email-api.md) documents a 64 KiB JSON request accepting `textBody`, `htmlBody`, or both; attachment references are not accepted.
- [ADR 0041](../../adr/0041-email-submission-contract.md) retains the exact text-only v1 fingerprint. [ADR 0251](../../adr/0251-outbound-html-content-and-fingerprint.md) defines HTML bounds, v2 fingerprint, schema 38 and MIME behavior.
- `src/backend/Domains/Email/EmailSubmission.cs` validates each content part and computes v1/v2 fingerprints.
- `src/backend/Applications/Email/PublicEmailEndpoints.cs` strictly parses both optional content fields and bounds raw request bytes.
- `src/backend/Infrastructures/Email/MimeKitEmailComposer.cs` composes plain text, HTML-only or `multipart/alternative` MIME.
- PostgreSQL schema 38 persists and compares both content fields; [ADR 0047](../../adr/0047-outbox-retention.md) continues to define payload retention.
- Existing artifact storage is bounded and immutable but is not yet an email payload store ([ADR 0143](../../adr/0143-immutable-artifact-storage.md)).

The HTML slice has local regression evidence, but it does not resolve staged upload, attachment storage, scanning, attachment lifecycle or deployment acceptance. Those remain separate design and test gates; no attachment capability is implied.

## Verification

See [implementation plan](plan.md), [tasks](tasks.md) and [evidence matrix](../evidenze.md). New acceptance tests must be observed failing before the corresponding implementation is added.
