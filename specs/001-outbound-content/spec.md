# Feature Specification: Outbound email content, addressing and attachments

**Feature Directory**: `specs/001-outbound-content`
**Created**: 2026-12-23 · **Updated**: 2026-12-24
**Status**: Partial implementation. The HTML content slice is implemented under ADR 0251 (schema 38), with its SMTP dispatch defect fixed in `c3c3442` (local evidence only; CI pending, no real relay tested). Cc, Bcc, Reply-To and fingerprint v3 (US-001-03) are implemented under [ADR 0253](../../adr/0253-address-roles-fingerprint-v3-and-mvp-send-contract.md) (schema 39), with local evidence only; CI is pending and no real relay was tested. Attachments (US-001-02) and the attachment policy (US-001-04) are implemented under [ADR 0282](../../adr/0282-attachments.md) (schemas 77–79), with local evidence only: they are off unless an operator switches them on, and the external gates (T110–T114, T120, T121) are open. The ADR lists where they differ from this specification.
**Input**: User-approved scope to support HTML and attachments in the Rystem email API; product owner decisions of 2026-12-24 recorded in [ADR 0252](../../adr/0252-in-house-mail-servers-and-platform-decisions.md); product owner MVP priority of 2026-12-24

Items marked **Proposed default (review)** are chosen to keep work unblocked. They are implementable as written and can be changed by the product owner; they are collected under [Proposed Defaults](#proposed-defaults-review).

## Release Scope

The MVP is an admin portal to configure domains, DNS and the rest of the service, plus REST APIs that send email from several configurable sender addresses with email templates, over both relay and direct-MX delivery on Azure, with mail that recipients treat as legitimate. This feature owns only the message content and send contract part of that. Templates are [feature 011](../011-email-templates/spec.md); relay and direct-MX delivery are [feature 002](../002-tenant-delivery/spec.md).

| Scope | Release | Stories | Requirements |
| --- | --- | --- | --- |
| Text and HTML that actually dispatches | **MVP** | US-001-01 | 001, 002, 005, 007, 010, 011 |
| Cc, Bcc, Reply-To | **MVP** | US-001-03 | 006, 012, 013 |
| Sender display name | **MVP** | US-001-05 | 022, 023 |
| OpenAPI description of the public API | **MVP** | US-001-06 | 024, 025 |
| Staged upload, attachments, content store | Later | US-001-02 | 003, 004, 008, 009, 014–018, 020, 021 |
| Tenant attachment and scan policy (API and portal) | Later | US-001-04 | 019 |

Requirement numbers are `001-FR-NNN`. Success criteria are marked individually. Domain and DNS configuration, DKIM/SPF/DMARC publication and transport reputation are needed for legitimacy and belong to the existing domain features and features 002 and 005.

No reason was found to bring attachments or the client SDK into the MVP: the MVP send contract defines fingerprint v3 with an empty attachment list, so adding them later needs no new fingerprint version and breaks no client (see [fingerprint versions](#idempotency-fingerprint-versions)).

## User Scenarios & Testing

### User Story 1 — Submit rich outbound content (Priority: P1, MVP) [US-001-01]

As an authorized tenant application, I want to submit plain-text and/or HTML content so recipients can receive a readable message in text and HTML-capable clients.

**Why this priority**: Rich content is a core capability in the agreed email scope and is needed before the service can cover the agreed email use cases.

**Independent Test**: Submit an authorized message through the public API, run the hosted dispatcher against a synthetic TLS relay, and verify the content parts on the captured wire and exact idempotent replay without sending to a real recipient.

**Acceptance Scenarios**

1. **Given** an authorized sender and valid content, **when** a message is accepted, **then** the durable message and MIME preserve the submitted text/HTML semantics and status still distinguishes transport acceptance from final delivery.
2. **Given** the same tenant/key/payload is submitted again, **when** the idempotency key is replayed, **then** the original message ID is returned and no second transport attempt is created.
3. **Given** a used idempotency key and any changed content, **when** the message is replayed, **then** the API returns a conflict and does not enqueue a second message.
4. **Given** malformed, empty or over-limit content, **when** it is submitted, **then** the request is rejected before durable enqueue and payload is not logged.
5. **Given** an accepted HTML-only or combined message, **when** the worker hands it to the configured relay, **then** the relay receives the signed MIME and the message does not end as `uncertain` because of its content type.

### User Story 3 — Address copies and replies (Priority: P1, MVP) [US-001-03]

As a tenant application, I want Cc, Bcc and Reply-To so I can send ordinary business email.

**Why this priority**: Basic addressing expected from an email API; it changes the fingerprint, so v3 also reserves the attachment list to avoid a second fingerprint migration.

**Independent Test**: Send one message with To, Cc, Bcc and Reply-To to a synthetic relay; verify the envelope lists all recipients, headers list To/Cc/Reply-To only, and a suppressed address in any list blocks the whole message.

**Acceptance Scenarios**

1. **Given** To, Cc and Bcc recipients, **when** the message is dispatched, **then** every address is an SMTP envelope recipient and no `Bcc` header or Bcc address appears in the MIME.
2. **Given** any To, Cc or Bcc address is suppressed for the tenant, **when** the message is submitted or before handoff, **then** the whole message is refused or failed as `recipient_suppressed`.
3. **Given** a previously accepted request without the new fields, **when** it is replayed after the upgrade, **then** it matches its original fingerprint and returns the original ID.
4. **Given** the same addresses moved between To, Cc and Bcc under one key, **when** replayed, **then** the API returns `idempotency_conflict`.

### User Story 5 — Show who is sending (Priority: P1, MVP) [US-001-05]

As a tenant administrator, I want to give each sender address a display name, so recipients see a recognizable sender such as "Acme Billing" instead of a bare mailbox.

**Why this priority**: Part of the MVP goal of mail that looks legitimate, across several configurable sender addresses.

**Independent Test**: In the portal, create two senders with different display names, send from each through the public API to a synthetic relay, and verify the `From` header, the unchanged envelope sender and DKIM verification; rename a sender with a message still queued.

**Acceptance Scenarios**

1. **Given** a sender with a display name, **when** a message from it is dispatched, **then** `From` carries the encoded name and the authorized address, and the DKIM signature verifies.
2. **Given** a sender without a display name, **when** dispatched, **then** `From` is the bare address as today.
3. **Given** a queued message, **when** the sender is renamed, **then** the message is dispatched with the name in force at acceptance and is not failed as unauthorized.
4. **Given** an invalid or misleading name, **when** saved, **then** it is rejected and the sender is unchanged.

### User Story 6 — Integrate from a published description (Priority: P1, MVP) [US-001-06]

As an application developer, I want an OpenAPI description of the public API, so I can integrate without reading the service's source.

**Why this priority**: The REST API is the MVP's integration surface; the client SDK comes later.

**Independent Test**: Validate the document with an independent OpenAPI validator and run contract tests that compare its operations, fields, limits and status codes with the running host.

**Acceptance Scenarios**

1. **Given** the public API is enabled, **when** the description is requested, **then** a valid OpenAPI 3.1 document is returned with only the public routes, bearer authentication, `Idempotency-Key`, limits, responses, error codes and retry rules.
2. **Given** the public API is disabled, **when** requested, **then** the route does not exist.
3. **Given** a route or field changes without updating the description, **when** tests run, **then** they fail.

### User Story 2 — Deliver attachments safely (Priority: P2, Later) [US-001-02]

As an authorized tenant application, I want to upload files and reference them when I send, so recipients receive the associated documents.

**Why this priority**: Attachments are explicitly in the agreed product scope, but they add durable storage, scanning, data lifecycle and resource-exhaustion risks that plain text does not have.

**Independent Test**: In an isolated environment with PostgreSQL, an object store and a clamd instance, upload synthetic files, send a message that references them, restart the worker, and verify exact attachment bytes and metadata on the captured wire, DKIM verification by an independent verifier, duplicate/conflicting idempotency, and that rejection, storage failure or scanner failure never causes an unsafe or duplicate handoff.

**Acceptance Scenarios**

1. **Given** a valid authorized upload request, **when** the bytes are received, verified, encrypted, stored and (if required) scanned clean, **then** the API returns a `ready` upload reference with its expiry.
2. **Given** ready uploads within the tenant's policy, **when** a message referencing them is accepted, **then** attachment bytes and safe metadata survive worker restart and are composed into MIME without payload exposure in logs.
3. **Given** a reference that is unknown, expired, deleted, not ready, or owned by another tenant, API key or sender, **when** a message is submitted, **then** the API refuses it with the single code `upload_unavailable` and no message or reference is stored.
4. **Given** policy `required` and an unavailable scanner, **when** a file is uploaded, **then** the API returns a retryable 503, stores no usable upload and never marks content clean.
5. **Given** infected content and policy `required`, **when** it is uploaded, **then** the API returns `malware_detected`, the stored bytes are deleted and the reference cannot be sent.
6. **Given** an accepted message whose upload has since expired, **when** the exact request is replayed with the same idempotency key, **then** the original message ID is returned.
7. **Given** content reaches its retention deadline, **when** maintenance runs, **then** object and database lifecycle follow the deletion policy without breaking status or idempotency guarantees.

### User Story 4 — Control attachment policy (Priority: P3, Later) [US-001-04]

As a tenant administrator, I want to set attachment limits and the malware scanning policy in the API and portal, so my organization's risk rules apply to every sending application.

**Why this priority**: Required by the agreed per-tenant limits and scanning decision; defaults are safe, so it can follow the storage foundations.

**Independent Test**: With a Playwright test, read and change the policy in the portal; with HTTP tests, verify CSRF, session, tenant isolation, ceiling enforcement, version conflicts, audit and enforcement on the next upload and send.

**Acceptance Scenarios**

1. **Given** a tenant without a stored policy, **when** it is read, **then** it shows 20 attachments, 52,428,800 bytes total and scanning `required`.
2. **Given** a value above the platform ceiling, **when** saved, **then** it is rejected and the policy is unchanged.
3. **Given** a lowered limit and uploads already staged, **when** a new message is submitted, **then** the current policy applies; previously accepted messages keep their attachments.
4. **Given** the policy changes from `off` to `required`, **when** a message references an unscanned upload, **then** it is refused with `attachment_scan_required`.

### Edge Cases

- Neither text nor HTML is supplied; both are empty; one is valid while the other contains invalid Unicode or prohibited controls. Attachments do not replace the requirement for a body.
- Duplicate JSON properties, unknown properties, malformed/expired upload references, the same upload listed twice, cross-tenant or unauthorized-sender references, unsupported media types and unsafe filenames.
- Boundary values: 0/1/20/21 attachments; total bytes at 52,428,800 and one above; 20/21 recipients across To/Cc/Bcc; 5/6 Reply-To; generated MIME at the MIME ceiling.
- Upload with wrong `Content-Length`, truncated body, wrong SHA-256, missing length (chunked), client disconnect, two concurrent uploads with one idempotency key, process crash after the object is written and before the row is `ready`.
- Concurrent exact retries, conflicting retries, key revocation or suppression after enqueue, worker restart, lease expiry during a large transfer, and ambiguous SMTP handoff.
- Object-store outage, object missing or tampered, unknown encryption key ID, scanner outage/timeout, scanner size limit exceeded, spool directory full, orphan cleanup, malware detection and retention races with enqueue.
- Relay advertises an SMTP `SIZE` smaller than the message.
- HTML containing active content or remote references; content must not be interpreted by the API or administrative UI.

HTML is opaque content and is not sanitized by the service. It is not executed or rendered by API/admin code; any future UI must safely encode it.

## API Contract

All public routes use the existing API key bearer authentication, ingress admission, HTTPS requirement and `no-store` responses of [`docs/public-email-api.md`](../../docs/public-email-api.md). Tenant identity comes only from the key. New errors carry `{"code":"..."}` and nothing else.

### Sender display name (MVP)

The display name is sender configuration, not a send request field. **Proposed default (review).**

- `POST /api/admin/email/senders` accepts an optional `displayName`.
- `POST /api/admin/email/senders/{id}/display-name` with `{"displayName": string|null, "expectedVersion": n}` sets or clears it; `expectedVersion` is the sender's `profileVersion`.
- Sender responses add `displayName` and `profileVersion`. Renaming is audited and does not change the authorization `version`, so queued messages are not invalidated.
- Rules: strict UTF-8 normalized to NFC, trimmed, 1–100 characters and at most 200 bytes; no control characters, line separators or bidirectional controls; no `@`, `<` or `>` (a name that looks like another address harms trust and spam scoring), and no `=?` (encoded-word syntax that recipients would decode into unchecked text). **Proposed default (review).**
- The name is copied to the message at acceptance, is not part of the idempotency fingerprint and is purged with the payload.

### OpenAPI description (MVP)

`GET /api/email/openapi.json`, served only when the public API is enabled, over HTTPS, without authentication because it holds no tenant data. **Proposed default (review).** It is a reviewed OpenAPI 3.1 JSON file kept with the code, covering the send and status routes and, when implemented, later public routes. Admin routes are excluded. It changes in the same commit as the behavior it describes.

### Staged upload (Later)

`POST /api/email/uploads` — one request per file; the body is the raw file bytes.

| Header | Rule |
| --- | --- |
| `Authorization` | Exactly one Bearer API key. |
| `Idempotency-Key` | Same character rules as message keys; separate namespace from message keys. |
| `Content-Length` | Required, 1 to the tenant's per-attachment limit. Chunked without length is 411. |
| `Content-Type` | The attachment media type (see rules below). |
| `Rystem-Sender-Id` | Sender UUID. |
| `Rystem-From` | Sender mailbox; authorized exactly as for sending. |
| `Rystem-File-Name` | Percent-encoded UTF-8 file name. |
| `Rystem-Content-SHA256` | 64 hex characters of the body digest. |

Responses: `201` `{uploadId, state:"ready", length, sha256, scan:"clean"|"not_scanned", expiresAt, duplicate:false}`; `200` with the same shape and `duplicate:true` for an exact repeat (the server need not read the body); `400` invalid header or `content_mismatch`; `401`; `403`; `409` `idempotency_conflict` or `upload_in_progress`; `411`; `413` `attachment_limit_exceeded`; `415` `unsupported_media_type`; `422` `malware_detected` or `attachments_disabled`; `429`; `503` `scanner_unavailable`, `content_storage_unavailable` or `storage_capacity_exceeded` with `Retry-After`.

- Authentication, sender authorization, header validation, policy and quota are checked before the body is read.
- `GET /api/email/uploads/{id}` returns `{uploadId, state:"receiving"|"ready"|"rejected"|"expired"|"deleted", length, sha256, scan, expiresAt}`; missing or foreign is 404.
- `DELETE /api/email/uploads/{id}` returns 204 for any upload of the caller, repeatable. It blocks new references; content needed by already accepted messages is kept until their payload is purged.
- Binding: an upload belongs to (tenant, API key, sender). Another key, even with the same grants, cannot reference it. **Proposed default (review).**
- Reuse: a ready upload may be referenced by several messages from the same key and sender until it expires. **Proposed default (review).**
- Expiry: 24 hours from creation; platform configurable between 1 and 72 hours. Expiry blocks new references only. **Proposed default (review)** for the configurable range.
- Retry: no partial or ranged resume; a failed upload is repeated in full with the same idempotency key. A repeat of an expired or deleted upload that an accepted message still references returns that `uploadId` with state `expired`/`deleted`; one that nothing references starts a new upload. **Proposed default (review).**

### File name and media type rules (Later)

- File name: strict UTF-8, normalized to NFC, 1–255 bytes; no control characters, no `/` or `\`, no Unicode bidirectional control characters, not `.` or `..`, no leading or trailing space. Invalid names are rejected, never silently rewritten (except NFC normalization). No extension block list. **Proposed default (review).**
- Media type: `type/subtype` from RFC 2045 token characters, at most 127 characters each, no parameters, stored lowercase. `multipart/*` and `message/*` are rejected. Declared type is not verified by content sniffing. **Proposed default (review).**

### Send request (address fields MVP, `attachments` Later)

`POST /api/email/messages` accepts the existing fields plus:

```json
{
  "cc": ["copy@example.net"],
  "bcc": ["hidden@example.net"],
  "replyTo": ["replies@example.net"],
  "attachments": [{"uploadId": "8d0f..."}]
}
```

- `recipients` remains the To list and stays required with at least one address. **Proposed default (review).**
- To + Cc + Bcc: at most 20 addresses in total, unique across all three lists.
- `replyTo`: at most 5 unique valid mailboxes. Reply-To need not be a verified sender and is not a recipient.
- `attachments`: ordered, 0–20 objects with exactly `uploadId`, no repeated ID. Empty arrays and omitted properties are equivalent. All attachments use `Content-Disposition: attachment`; inline/Content-ID parts are out of scope.
- The JSON request limit stays 64 KiB and body part limits stay 32 KiB.
- New responses: `409` `upload_unavailable` or `attachment_scan_required`; `422` `attachment_limit_exceeded` or `attachments_disabled`; `503` `content_storage_unavailable` or `storage_capacity_exceeded`.

Status gains the failure values `attachment_rejected` and `message_too_large`. Clients must tolerate unknown values.

### Idempotency fingerprint versions

This table is the single version sequence of the content fingerprint (`email_outbox.fingerprint_version`, tag `rystem.email.submission.vN`). Any feature that adds a meaningful send member takes the next number here.

| Version | Used when the request has | Defined by | Status |
| --- | --- | --- | --- |
| 1 | `textBody` only, no member below | ADR 0041 | Implemented |
| 2 | `htmlBody`, no member below | ADR 0251 | Implemented |
| 3 | `cc`, `bcc`, `replyTo` or `attachments`, without `unsubscribe` | this feature ([layout](plan.md#fingerprint-v3)) | MVP; attachments Later |
| 4 | a message submitted by a mail client (no REST request) | [feature 009](../009-imap-submission-auth/spec.md), schema 64 | Implemented |
| 5 | `unsubscribe` | [feature 002](../002-tenant-delivery/plan.md#fingerprint-v5) | Implemented (schema 67) |
| 6 | — | next free | — |

- A request always takes the lowest version that can express it. A published layout never changes, so earlier replays keep matching.
- v5 is the v3 layout under the v5 tag, followed by `lp(mode) lp(url|"") lp(mailto|"")`. Feature 002 defines how these values are normalized. A server-generated hosted unsubscribe token is not included.
- Separate namespaces, not part of this sequence: the attachment descriptor digest (`rystem.email.attachment.v1`) and the templated request fingerprint of feature 011 (`rystem.email.template-request.v1`, stored in `request_fingerprint`, used only for replay). The stored content fingerprint of a templated message follows the table above, applied to the rendered content.
- A templated request with `unsubscribe` uses `rystem.email.template-request.v2`: the v1 layout under the v2 tag followed by the same three fields. v1 stays unchanged for requests without it.
- The display name is sender configuration and is in no fingerprint.

### Tenant attachment policy (administration, Later)

`GET` and `POST /api/admin/email/attachment-policy`, tenant administrator session, completed password change, CSRF on POST.

`malwareScan` is the tenant's single scan policy. This feature applies it to outbound attachments; features 004 and 008 may apply the same policy to whole inbound and mailbox messages, and own that behavior. The attachment limits apply to outbound submissions only.

Fields: `malwareScan` (`off`|`required`), `maxAttachmentsPerMessage` (0–20; 0 disables attachments), `maxBytesPerAttachment`, `maxTotalBytesPerMessage` (1–52,428,800; per attachment ≤ total), `version` (`expectedVersion` on write). The read model also returns the platform ceilings and whether attachments and a scanner are configured, without addresses of infrastructure.

## Requirements

### Functional Requirements

- **001-FR-001**: The API MUST support plain-text and HTML message content, with at least one non-empty content alternative.
- **001-FR-002**: The MIME composer MUST represent submitted content using standards-compliant text/HTML MIME parts and MUST preserve the existing server-owned envelope, date, Message-ID and DKIM-signing boundaries.
- **001-FR-003**: The service MUST support staged attachment uploads and reference only authorized, unexpired uploads from the same tenant, API key and sender when submitting an email.
- **001-FR-004**: The platform ceiling MUST be 20 attachments and 50 MB of decoded attachment bytes per message (implemented as 52,428,800 bytes, **Proposed default (review)**); a tenant MAY lower count, per-attachment and total limits and MUST NOT raise them.
- **001-FR-005**: The service MUST persist the complete content needed for dispatch before returning acceptance; worker restart MUST NOT lose accepted content.
- **001-FR-006**: The idempotency fingerprint MUST cover all semantically relevant content, address lists and their roles, attachment order, names, media types and content digests; exact replay/conflict behavior MUST remain atomic. Versions MUST follow the [single version sequence](#idempotency-fingerprint-versions): requests using none of Cc, Bcc, Reply-To, attachments or unsubscribe keep their v1/v2 fingerprint.
- **001-FR-007**: Any rejection before durable enqueue MUST leave no dispatchable message or dangling attachment reference.
- **001-FR-008**: Attachment content MUST be treated as untrusted. Under `required`, content without a `Clean` verdict MUST NOT be accepted or dispatched; an unavailable or inconclusive scanner MUST produce a retryable refusal, never a bypass or accept-and-hold.
- **001-FR-009**: Attachment bytes MUST be stored through `IContentStore` in object storage, encrypted before upload, tenant-scoped, verified by length and SHA-256, with PostgreSQL holding metadata, state and references, and with explicit deletion, backup and restore behavior.
- **001-FR-010**: Logs, telemetry, errors and ordinary message-status responses MUST NOT expose message bodies, attachment bytes, file names, addresses or secrets.
- **001-FR-011**: Existing plain-text clients, current sender authorization, suppression, quotas, tenant isolation and status semantics MUST remain compatible unless a versioned API change is approved.
- **001-FR-012**: The send contract MUST support Cc, Bcc and Reply-To with the limits above; Bcc addresses MUST NOT appear in any header.
- **001-FR-013**: Suppression, tenant bounce hold, bounce feedback and feedback correlation MUST apply to every envelope recipient regardless of list. The recipient position used by feedback, status and events (feature 003 `recipientIndex`) is the zero-based position in the concatenation To, Cc, Bcc.
- **001-FR-014**: Upload, composition, DKIM signing and transport MUST stream content in bounded buffers; no component may hold a whole attachment or whole large message in managed memory.
- **001-FR-015**: Temporary dispatch files MUST be private, encrypted with an in-memory key, removed after use and never treated as a durable queue.
- **001-FR-016**: Claim lease, preparation budget, handoff lease and transport timeout MUST scale with message size within fixed upper bounds, keeping the rule that nothing after durable handoff is retried.
- **001-FR-017**: Uploads MUST be bounded per tenant and per process (pending bytes and count, retained bytes, concurrent requests, duration).
- **001-FR-018**: Expired and unreferenced content, rejected content and abandoned partial uploads MUST be deleted automatically and idempotently; referenced content MUST be kept until the referencing payloads are purged (ADR 0047: 30 days after terminal state).
- **001-FR-019**: The tenant attachment policy MUST be manageable through an authenticated, CSRF-protected, versioned and audited admin API and the portal.
- **001-FR-020**: Attachment, upload, content storage and scanning capabilities MUST be disabled by default and require explicit configuration and restricted database roles.
- **001-FR-021**: When the relay advertises a `SIZE` below the composed message size, the service MUST fail the message definitively as `message_too_large` without sending content. **Proposed default (review).**
- **001-FR-022**: A sender MUST support an optional validated display name, configurable through the admin API and portal, used in the `From` header of messages accepted while it is set.
- **001-FR-023**: Changing a display name MUST be audited, concurrency-checked and MUST NOT change the sender's authorization version or invalidate queued messages.
- **001-FR-024**: The service MUST publish an OpenAPI 3.1 description of the public API, including authentication, idempotency, limits, error codes and retry rules.
- **001-FR-025**: Automated contract tests MUST fail when the description and the public routes, request fields, limits or status codes diverge.

### Key Entities

- **Message content**: Authorized text and/or HTML alternatives, address lists and ordered attachment references plus immutable message metadata.
- **Staged upload**: Tenant-, key- and sender-bound encrypted object with length, content digest, descriptor digest, file name, media type, scan verdict, expiry and state.
- **Content object**: Encrypted bytes in object storage addressed by tenant and random content ID; no names or addresses in the key.
- **Attachment policy**: Per-tenant outbound limits and the tenant `off`/`required` scan policy, versioned and audited.
- **Outbox message**: Existing durable message identity, authorization fence, idempotency namespace, delivery state and retention lifecycle, now with address roles and attachment links.

## Success Criteria

- **001-SC-001** (MVP): Valid plain-text, HTML, and combined-content contract tests pass and produce independently parseable MIME with expected parts, through the real transport adapter.
- **001-SC-002** (MVP for content and addressing; Later for attachments): Exact retries return one message identity; payload changes conflict; tests cover changed HTML, address roles, Reply-To, attachment name, type, order and bytes.
- **001-SC-003** (Later): Invalid, oversized, unscanned-under-required, infected or unavailable-storage attachment cases cannot reach transport.
- **001-SC-004** (Later): A worker restart after durable acceptance preserves the exact attachment bytes or fails safely without duplicate delivery.
- **001-SC-005** (MVP): Existing text-only API contract and all applicable regression tests pass.
- **001-SC-006** (Later): A 50 MiB, 20-attachment message is uploaded, signed and handed to a synthetic TLS relay with independently verified DKIM, while the increase in live managed memory stays under 64 MiB. **Proposed default (review)** for the threshold.
- **001-SC-007** (Later): Expired unreferenced content is deleted from object storage within one hour of expiry while maintenance is running.
- **001-SC-008** (Later): Storage, scanner, restore and hosted transport acceptance evidence is recorded before attachment sending is enabled in a production deployment.
- **001-SC-009** (MVP): Messages from two configured senders, with display name, Cc, Bcc, Reply-To, text and HTML, sent from Azure through the production relay to at least two major mailbox providers, report DKIM and DMARC pass and are recorded with their inbox or spam placement; the same is repeated over direct-MX once feature 002 provides it.
- **001-SC-010** (MVP): The published description passes an independent OpenAPI validator and the contract tests.

## Proposed Defaults (review)

| Topic | Default |
| --- | --- |
| Display name | Set per sender by the administrator only; no per-request override; no `@`, `<`, `>`; up to 100 characters. |
| OpenAPI | Hand-maintained 3.1 JSON, served anonymously at `/api/email/openapi.json` when the public API is enabled. |
| Body alternatives | The service does not generate text from HTML; the documentation asks callers to send both. |
| "50 MB" | 52,428,800 decoded bytes; composed MIME ceiling 75,497,472 bytes (72 MiB). |
| Upload shape | One authenticated raw-body request per file with metadata in headers. |
| Upload binding and reuse | Tenant + API key + sender; reusable until expiry. |
| Expiry | 24 h, platform configurable 1–72 h, not tenant configurable. |
| Tenant default policy | Attachments on when the platform enables them, platform maximums, scanning `required`. |
| Scan scope | Outbound submissions: attachments only; text and HTML body fields are not sent to the scanner. Whole-message scanning of inbound and mailbox content is defined by features 004 and 008. |
| Scanner "limits exceeded" result | Treated as rejection (`malware_detected`), never as clean. |
| Encrypted archives | Not alerted; accepted if otherwise clean. |
| Per-tenant quotas | 200 staged unreferenced uploads, 1 GiB staged unreferenced, of which one API key may hold 100 and 512 MiB; 10 GiB total retained attachment bytes. |
| Upload concurrency | 8 per process, of which 4 for an organization and 2 for an API key (`429 upload_concurrency_limit`); 5 minute request deadline; at least 64 KiB a second and no silence over 15 seconds (`408 upload_too_slow`). Every 429 and 503 of an upload carries `Retry-After`. |
| Body storage | Bounded text/HTML stay in PostgreSQL outbox columns; only attachments go to `IContentStore`. |
| Retention | Attachments follow payload retention (30 days after terminal state), including `accepted_by_transport`. |
| Local content backend | Development and testing only. |
| To list | `recipients` stays required; Bcc-only messages are refused. |

## Assumptions and Boundaries

- This feature expands the existing Rystem REST API; ACS API/SDK compatibility is not required.
- Current plain-text and HTML submissions must continue to work.
- Arbitrary raw MIME, caller-controlled headers, inline images, resumable/chunked upload and attachment download APIs are out of scope.
- This feature does not select a tenant transport; relay and direct-MX routing, both in the MVP, are feature 002. Templates are feature 011. SMTP submission of attachments is feature 009. Events and webhooks are feature 003.
- `IContentStore` and `IContentScanner` are owned here and reused by features 004, 008 and 009, which own their own references and retention.
- No attachment capability is considered enabled for production until its security and operational gates are satisfied.
- A 50 MB attachment set produces about 70 MB of MIME, which many remote systems and relays reject (ADR 0252).
- The MVP targets transactional mail. Marketing or bulk mail would additionally need `List-Unsubscribe` (RFC 8058) and unsubscribe handling, which are not specified here.

## Existing Behavior and Gap

Observed in the repository:

- [`docs/public-email-api.md`](../../docs/public-email-api.md): 64 KiB JSON request accepting `textBody`, `htmlBody`, or both. `src/backend/Applications/Email/PublicEmailEndpoints.cs` rejects unknown members, so `cc`, `bcc`, `replyTo` and `attachments` are refused today.
- `src/backend/Domains/Email/EmailSubmission.cs`: one ordered recipient list (1–20), subject, 32 KiB body parts, fingerprint v1 (text) and v2 (HTML). [ADR 0041](../../adr/0041-email-submission-contract.md), [ADR 0251](../../adr/0251-outbound-html-content-and-fingerprint.md).
- `src/backend/Infrastructures/Administration/AdministrationMigration038.cs`: current enqueue (18 arguments), claim (2 minute lease) and retention functions; `email_outbox.recipients` drives suppression, bounce recording and feedback resolution.
- `src/backend/Infrastructures/Email/MimeKitEmailComposer.cs`: plain, HTML-only or `multipart/alternative` MIME with To only, fully buffered in memory.
- Size ceilings: `OutboundEmail.MaximumMimeBytes` 128 KiB (`src/backend/Business/Email/EmailTransport.cs`), 10 MiB in `src/backend/Infrastructures/Email/DkimMimeSigner.cs`, 64 KiB Kestrel limit in `src/backend/Applications/Program.cs` and 64 KiB in `deploy/nginx/nginx.conf`, which exposes only the two message routes.
- Timing: `OutboxDispatchService` preparation 30 s and handoff 60 s, `MailKitEmailTransport.HandoffTimeout` 45 s, fixed 2 minute leases.
- Admission: 30 requests per minute per source bucket (migration 026), 600 authentications per minute globally (023), 60 sends per key and 200 per tenant per minute (025). A message with 20 attachments needs 21 requests.
- Storage: `IArtifactStore` ([ADR 0143](../../adr/0143-immutable-artifact-storage.md)–[0145](../../adr/0145-s3-immutable-artifact-storage.md)) buffers at most 8 MiB, takes already encrypted bytes and has no delete. It stays for its current use and is not an email content store.
- Senders: `email_senders` (migration 019) has an address and enabled flag only; `MimeKitEmailComposer` sends an empty display name. `TenantDatabase.ValidateAsync` pins the tenant role's column privileges on that table. Several senders, sender groups and per-key grants already exist in the API and portal (`src/frontend/SenderPanel.tsx`).
- No OpenAPI description exists.
- No upload API, scanner, content encryption, Cc, Bcc, Reply-To or attachment policy exists.

**HTML dispatch correction** (`c3c3442`, recorded in ADR 0251): the first HTML increment (`2ecc2bb`) composed HTML messages but the relay adapter accepted only a single `text/plain` body, so they ended as `uncertain` without reaching the relay. `MailKitEmailTransport` now accepts exactly plain, HTML, or plain then HTML in `multipart/alternative`, each part base64 UTF-8. Local evidence: `MailKitEmailTransportTests` (15 passed, after an observed failure of the two HTML variants); full suite Domains 116 passed, Applications 429 passed, 2 skipped, 0 failed; six SMTP TLS lab cases with independent DKIM verification. The CI run is pending, the Postfix lab is not recorded for this change and no real relay was tested.

The HTML slice has local regression evidence. It does not include staged upload, attachment storage, scanning, attachment lifecycle or deployment acceptance.

## Verification

| Scenarios | Evidence |
| --- | --- |
| US-001-01 | `EmailSubmissionTests`, `MimeKitEmailComposerTests`, `MailKitEmailTransportTests`, `AdminHttpTests`, TLS relay lab |
| US-001-02 | Content store, scanner, upload HTTP, dispatch and restart tests; large-message test; object store and clamd labs |
| US-001-03 | Domain fingerprint tests, HTTP, suppression and wire tests |
| US-001-05 | Sender persistence/HTTP tests, wire and DKIM tests, `src/frontend/tests/senders.spec.ts` |
| US-001-06 | `OpenApiContractTests.cs` and an independent validator |
| US-001-04 | Policy HTTP tests and `src/frontend/tests/attachment-policy.spec.ts` |

See [implementation plan](plan.md), [tasks](tasks.md) and [evidence matrix](../evidenze.md). New acceptance tests must be observed failing before the corresponding implementation is added.
