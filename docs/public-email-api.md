# Public email submission and status API

.NET applications can use the [client SDK](dotnet-sdk.md), which handles retries, attachments and webhook verification.

Opt-in with `EmailPublicApi:Enabled=true`; administration and migrated tenant security must be initialized. Configure five distinct existing restricted database capabilities in the same schema using `ConnectionStrings:PostgresApiKeyIngress`, `PostgresApiKeyAuthentication`, `PostgresApiKeySendAuthorization`, `PostgresEmailOutbox`, and `PostgresOutboxStatus`. Each is validated before serving; never use the migration owner or admin runtime credential for these roles. HTTPS must be established by the host; forwarded headers are not trusted by the API.

`POST /api/email/messages`: exactly one Authorization: Bearer credential and Idempotency-Key header (1–128 canonical characters). JSON object with senderId (UUID), from, recipients (the To list, at least one address), optional `cc`, `bcc` and `replyTo` arrays, subject, and at least one of optional `textBody` or `htmlBody`. To, Cc and Bcc together hold at most 20 addresses, unique across the three lists after normalization; `replyTo` holds at most 5 unique mailboxes, which need not be verified senders and are not recipients. For `cc`, `bcc` and `replyTo`, an empty array, `null` and omission are equivalent. Each supplied content part is limited to 32 KiB UTF-8 after CRLF normalization; the complete JSON request remains limited to 64 KiB. Unknown or repeated JSON members are rejected. HTML is treated as opaque message content, not sanitized or rendered by the service; administrative clients must not treat it as trusted UI. Files are sent by naming uploads in `attachments` ([attachments](#attachments)). No raw MIME, caller-controlled headers, tenant identity or client-supplied authorization. Bcc addresses are envelope recipients only and are written to no header because of that role; an address also used as `from` or in `replyTo` appears there. Suppression, bounce hold, quotas and bounce feedback apply to every To, Cc and Bcc recipient: one suppressed address refuses the whole message. Admission/authentication runs before body reading. Current sender authorization and durable atomic quota/idempotency checks apply. Without Cc, Bcc and Reply-To, text-only submissions retain fingerprint v1 and submissions containing HTML use fingerprint v2; a request with any of the three uses fingerprint v3 ([ADR 0253](../adr/0253-address-roles-fingerprint-v3-and-mvp-send-contract.md)). Moving an address between lists or reordering a list under the same idempotency key is a conflict.

Responses: 202 with messageId, duplicate and relative Location for a new or exact duplicate enqueue; 400 malformed/insecure; 401 invalid bearer; 403 denied sender, `service_archived` when the service of the key is archived, or `subscription_inactive` when the organization's [Marketplace subscription](marketplace.md) is pending, suspended or cancelled; 409 idempotency conflict, recipient suppressed, `transport_not_configured` when the organization has no usable delivery option, or `sender_domain_not_ready` when it sends directly and the sender domain lacks a required record ([tenant delivery](tenant-delivery.md)) (code only); 413 excessive body; 415 non-JSON; 429 rate limited, 503 capacity (Retry-After 60 seconds). No SMTP call in the endpoint.

## Sending limits and pause

Every message is counted in recipients (To, Cc and Bcc) against what the organization may send in an hour and in a day, whichever key, service or program sends it ([specification](../specs/015-sending-limits/spec.md)). A refusal stores nothing and counts nothing; a repeated `Idempotency-Key` of an accepted message is answered `202` and counted once.

| Answer | Body | Meaning |
| --- | --- | --- |
| 429 with `Retry-After` | `{"code":"sending_limit_reached","window":"hour"\|"day","retryAfterSeconds":n}` | the limit of that window is used up: try again after `n` seconds |
| 422 | `{"code":"too_many_recipients","maximum":n}` | more recipients than one message may have; retrying does not help |
| 403 | `{"code":"sending_paused"}` | the organization's sending is paused; the portal says why, and only the platform operator releases it |

A `429` without a `code` is the request rate of the key or the organization.

## Content filter

Where the installation runs a [content filter](content-filtering.md), a message is checked for spam and abuse before it is accepted.

| Answer | Body | Meaning |
| --- | --- | --- |
| 422 | `{"code":"content_rejected"}` | judged spam or abuse: nothing is stored or counted; do not retry unchanged |
| 503 with `Retry-After` | `{"code":"content_check_unavailable"}` | no verdict on its content: the filter did not answer in time, or cannot be reached and this installation does not take mail unchecked. Retry with the same `Idempotency-Key` |

Capacity is 10,000 unfinished messages per tenant; finished messages do not count. A host that serves this API and its workers (the `Combined` profile) runs retention and DNS refresh by default, so it also needs `ConnectionStrings__PostgresOutboxRetention`, `ConnectionStrings__PostgresDnsWorker` and a resolver, or an explicit `false` for the worker ([ADR 0254](../adr/0254-continuity-of-sending.md); read the data erasure note in [database runtime](database-runtime.md#schema-41-outbox-capacity-and-worker-defaults-adr-0254) before upgrading).

The `From` header carries the sender's display name when the administrator configured one ([sender administration](sender-administration.md#display-name)); it is not a request member. Send both `textBody` and `htmlBody` where you can: the service does not derive text from HTML.

## Attachments

Where the operator switched them on (`EmailAttachments:Enabled`, [ADR 0282](../adr/0282-attachments.md)), a file is uploaded first and then named in a send request. Organizations set their own [rules](attachment-policy-administration.md): how many files, how large, and whether they are checked for viruses (required unless changed).

### Upload

`POST /api/email/uploads`, one request per file; the body is the file itself.

| Header | Rule |
| --- | --- |
| `Authorization` | exactly one Bearer API key |
| `Idempotency-Key` | same characters as for messages, in a namespace of its own |
| `Content-Length` | required, 1 to the organization's limit for one file (at most 52,428,800) |
| `Content-Type` | the media type of the file, `type/subtype` without parameters; not `multipart/*` or `message/*` |
| `Rystem-Sender-Id`, `Rystem-From` | the sender the file will be sent from, authorized as for sending |
| `Rystem-File-Name` | the name, as percent-encoded UTF-8: 1 to 255 bytes, no `/`, `\`, control or direction characters |
| `Rystem-Content-SHA256` | the SHA-256 of the body, 64 hexadecimal characters |

```bash
curl --fail-with-body https://mail.example.com/api/email/uploads \
  -H "Authorization: Bearer $RYSTEM_KEY" -H "Idempotency-Key: invoice-4711-pdf" \
  -H "Content-Type: application/pdf" -H "Rystem-Sender-Id: $SENDER_ID" -H "Rystem-From: billing@example.com" \
  -H "Rystem-File-Name: invoice%204711.pdf" -H "Rystem-Content-SHA256: $(sha256sum invoice.pdf | cut -d' ' -f1)" \
  --data-binary @invoice.pdf
```

`201` returns `uploadId`, `state` (`ready`), `length`, `sha256`, `scan` (`clean`, or `not_scanned` where the organization does not require the check), `expiresAt` and `duplicate` (`false`). The same request again answers `200` with `duplicate: true`.

| Answer | `code` | Meaning |
| --- | --- | --- |
| 400 | `content_mismatch` or none | the body does not have the announced length or digest, or a header is invalid |
| 403 | — | the key may not send from this sender |
| 408 | `upload_too_slow` | the file arrived below 64 KiB a second, or nothing for 15 seconds; nothing was stored, repeat the whole upload with the same key |
| 409 | `idempotency_conflict`, `upload_in_progress`, `upload_unavailable` | another file under this key; the same upload is still arriving; it was deleted while arriving |
| 411 | — | no `Content-Length` |
| 413 | `attachment_limit_exceeded` | larger than one file may be |
| 415 | `unsupported_media_type` | the media type is not accepted |
| 422 | `malware_detected`, `attachments_disabled` | the virus check found a threat (the bytes are removed); attachments are off |
| 429 with `Retry-After` | `upload_concurrency_limit` | this key or its organization already has as many uploads in progress as it may; a `429` without a `code` is the request rate, or too many uploads at once from one address |
| 503 with `Retry-After` | `scanner_unavailable`, `content_storage_unavailable`, `storage_capacity_exceeded` | nothing usable was stored; repeat the whole upload with the same key |

There is no partial upload: a failed one is sent again in full. `GET /api/email/uploads/{id}` returns `uploadId`, `state` (`receiving`, `ready`, `rejected`, `expired`, `deleted`), `length`, `sha256`, `scan` and `expiresAt`. `DELETE /api/email/uploads/{id}` answers `204`, also when repeated: no new message can name the file, and accepted messages keep it. An upload of another key or organization is `404`.

An upload belongs to the key and sender that made it, can be named by several messages and expires after 24 hours (the operator may set 1 to 72).

### Send

```json
"attachments": [{"uploadId": "8d0f1c2e-..."}, {"uploadId": "b4a7..."}]
```

Up to 20 different uploads, in the order they appear in the message, together at most 52,428,800 bytes or the organization's lower limits. All are sent as `Content-Disposition: attachment`; there are no inline images. `null`, `[]` and omission are equivalent. A message still needs `textBody` or `htmlBody`, or a template. The fingerprint (version 3) covers each file's name, type, length, digest and position, not its upload ID: the same files uploaded again under the same message key are a duplicate, and a replay is recognized after the uploads expired.

| Answer | `code` | Meaning |
| --- | --- | --- |
| 409 | `upload_unavailable` | an upload is unknown, not ready, expired, deleted, or of another key or sender; nothing was accepted |
| 409 | `attachment_scan_required` | a file was uploaded while no check was required and it is required now: upload it again under a new `Idempotency-Key` |
| 422 | `attachment_limit_exceeded`, `attachments_disabled` | more or larger files than the organization allows, or none |

The [content filter](#content-filter) judges the text, the subject, the sender's name and the names and types of the files, not their bytes, which the virus check reads.

A message with files can end as `failed` with `attachment_rejected` (the check found a threat when the message was about to leave) or `message_too_large` (the relay or the recipient's server takes no message of that size: 50 MiB of files is about 70 MiB of email, more than most accept). While the scanner or the stored files cannot be read it stays pending and is tried again.

### Limits

An organization holds at most 200 uploads and 1 GiB not yet used by a message, of which one API key may hold 100 and 512 MiB, and 10 GiB of stored files in all; past any of these an upload is answered `503 storage_capacity_exceeded`. The public edge takes 4 uploads at once from one address and 16 in all, and 5 new ones a second from one address (20 in all) after short bursts; past these it answers `429` without a body and `Retry-After: 5`. Every `429` and `503` of an upload says in `Retry-After` how many seconds to wait. A process takes 8 uploads at once, each within 5 minutes, of which one API key may hold 2 and one organization 4: a client that uploads the files of a message does so two at a time. A file must arrive at 64 KiB a second or more, with no silence longer than 15 seconds; only the time spent waiting for the client counts. Every upload and send also counts against the request rate of its source (30 a minute): a message with 20 files takes 21 requests. Attachments do not change what is billed: accepted recipients.

## Unsubscribe

The optional `unsubscribe` member adds the `List-Unsubscribe` header, signed with DKIM. It works with inline content and with templates, is part of idempotency, and `null` or omission means none.

```json
"unsubscribe": { "mode": "hosted" }
"unsubscribe": { "mode": "custom", "url": "https://lists.example.com/u/8f2c", "mailto": "leave@example.com" }
```

- `hosted`: the platform issues a link of its own and adds `List-Unsubscribe-Post: List-Unsubscribe=One-Click` (RFC 8058). Exactly one recipient, no `cc` or `bcc`. The platform administrator must first set the public address (**Platform delivery → Unsubscribe links**); without it the answer is `409 unsubscribe_unavailable`.
- `custom`: your own `url` (https, at most 900 characters), `mailto` (a bare address) or both. With a `url` the one-click header is added too, so your endpoint must accept that `POST`.

An invalid value is `400 invalid_unsubscribe`. A recipient who used a hosted link is refused with `409 recipient_unsubscribed` for later messages **of that sender address** that carry `unsubscribe`, hosted or custom; messages without it, such as receipts, are still sent. The organization sees the list and can remove entries under **Suppressions**. Links work for one year.

The link is anonymous and served by the public API host:

| Request | Answer |
| --- | --- |
| `GET /api/email/unsubscribe/{token}` | A confirmation page (English and Italian). Changes nothing, because mail scanners follow links. |
| `POST /api/email/unsubscribe/{token}` with the form field `List-Unsubscribe=One-Click` | `200`, whether or not the token is known. |

```bash
curl -X POST -d 'List-Unsubscribe=One-Click' https://mail.example.com/api/email/unsubscribe/<token>
```

At most 16 such requests run at once per process, separately from sending, and they count against no send limit. The application writes no request lines and the edge no access log, because the path is the credential.

## Templates

With `EmailTemplates:Enabled=true` a request may carry `templateId`, optional `templateVersion` and `variables` instead of `subject`, `textBody` and `htmlBody`; `202` then also returns `templateVersion`. Rendering happens once, before the message is stored. See [email templates](email-templates.md) for the request, codes, limits and idempotency. `PostgresEmailOutbox` then also holds three template functions ([database runtime](database-runtime.md#schema-57-to-59-email-templates-adr-0266)). Requests without `templateId` behave as before.

## OpenAPI description

`GET /api/email/openapi.json` returns the OpenAPI 3.1 description of this API: authentication, idempotency, limits, error codes and retry rules. It is anonymous, HTTPS only, served only when the public API is enabled, and lists no administrative route. The public NGINX edge admits it for GET. The document is maintained by hand in `src/backend/Applications/Email/openapi/email-v1.json` and embedded in the application. `OpenApiContractTests` compares its operations, request members, limits, status codes, headers, response members and error, state and failure values with the running host; `tools/openapi/validate.sh` checks it with a pinned independent validator (Python with venv and PyPI access). Change the description together with the API.

## Status

`GET /api/email/messages/{id}`: same HTTPS and bearer admission. 200 with messageId, state, attemptCount, createdAt, completedAt, failure, temporaryBounces, hardBounces, transport and recipients. State accepted_by_transport is not final delivery: the relay accepted at least one recipient. A relay that cannot be reached or answers temporarily leaves the message pending and it is tried again after about 1, 5, 15, 30, 60, 120 and then every 240 minutes, until the organization's retry window (default 120 hours) ends it as `failed` with failure `expired`; attemptCount has no fixed maximum. A message is `uncertain`, and never sent again, only when the connection was lost after the message data started and before a final reply ([ADR 0261](../adr/0261-relay-delivery-units.md)). Missing, foreign or inaccessible messages all 404. Responses are no-store. No body, address, sender, credential or tenant data in status: recipients are identified by their position. Bounce counts cover To, Cc and Bcc recipients. API remains disabled by default; deployment, trusted network ingress and end-to-end acceptance required.

### Recipients

`transport` is `platform_relay`, `tenant_relay` or `direct`. `recipients` has one entry per envelope address: `index` (position in `recipients`, then `cc`, then `bcc`, from 0), `state`, `attemptCount`, `smtpCode`, `enhancedStatus`, `reason` and `updatedAt`.

| `state` | Meaning |
|---|---|
| `pending` | Not handed over yet. |
| `relayed` | A relay accepted it. What happens after is known only from a later report. |
| `delivered` | The recipient's server accepted it (direct delivery). Not proof of inbox placement. |
| `deferred` | Temporary failure; the service or the remote server retries. |
| `bounced` | Permanent failure, at sending time or by a later report. |
| `failed` | Not delivered for another final reason: retries ended, permission withdrawn, address suppressed, delivery option unusable. |
| `uncertain` | The connection was lost during the handoff; it is not sent again. |

`smtpCode` and `enhancedStatus` are those of the sending session and are null for an outcome learned from a later report. `reason` is null or one of `mailbox_unknown`, `rejected`, `domain_invalid`, `null_mx`, `message_too_large`, `temporary`, `throttled`, `dns_unavailable`, `connection_failed`, `tls_policy`, `expired`, `authorization_denied`, `recipient_suppressed`, `transport_unavailable`, `handoff_unknown`, `complaint` or `attachment_rejected`.

```json
{"index":1,"state":"bounced","attemptCount":1,"smtpCode":550,"enhancedStatus":"5.1.1","reason":"mailbox_unknown","updatedAt":"2026-12-25T10:00:00+00:00"}
```

## Events

`GET /api/email/messages/{id}/events?after=<sequence>&limit=<1..100>` returns what happened to one message, oldest first, with the same key scope and admission as status. Both parameters are optional (`after=0`, `limit=100`).

```json
{"events":[{"specVersion":"1","id":"evt_0192f0c47a3e4c1a9b0e5d2f4a6b8c10","type":"email.bounced",
  "occurredAt":"2026-12-25T10:00:00.123Z","tenantId":"22222222-2222-4222-8222-222222222222",
  "data":{"messageId":"33333333-3333-4333-8333-333333333333","sequence":3,"recipientIndex":0,"transport":"direct",
    "attempt":1,"smtpCode":550,"enhancedStatus":"5.1.1","reason":"mailbox_unknown","final":true}}],
 "nextAfter":null}
```

Types: `email.accepted` (message), `email.relayed`, `email.delivered`, `email.deferred`, `email.bounced`, `email.failed`, `email.uncertain` (recipient). `email.complained` (recipient) means a mailbox provider reported that a recipient marked the message as spam ([spam complaints](spam-complaints.md)); its `reason` is `complaint`, and it has no `recipientIndex` or `attempt` when the report does not say which of several recipients complained. `sequence` increases strictly within a message and may be used as cursor: pass the last one seen as `after`. `nextAfter` is not null when more events already exist. `final: false` means a later event may still follow, for example `email.bounced` after `email.relayed`. Message events have no `recipientIndex`, `attempt`, `smtpCode`, `enhancedStatus` or `reason`. Ignore unknown members.

An event is written in the same transaction as the change it reports, so it exists exactly when the change does. Events are kept for 30 days; messages accepted before the upgrade to schema 68 have none for what happened earlier. To be told instead of asking, use [webhooks](webhooks.md). An unknown message, one of another key and one the key may no longer read all answer 404. Behind the public NGINX edge these two parameters are the only ones admitted anywhere ([ADR 0272](../adr/0272-mail-event-outbox.md)).

Acceptance (#146, ADR 0118): hosted HTTPS API exercises real five-role PostgreSQL deployment, strict malformed/duplicate JSON and body bounds, invalid/foreign/revoked key, current sender authorization, suppression, exact idempotency, scoped metadata-only status, rate limit and disabled/misconfigured startup. Tests use synthetic data and do not send SMTP. UTF-8 and deferred JSON string decoding failures return 400.

See [container deployment preparation](container-deployment.md) for image targets and external configuration boundaries.

Acceptance (#148, ADR 0120): the existing isolated real Postfix hosted-dispatch lab now submits its successful message through the actual role-validated HTTPS public API, asserts pending status, runs the hosted fenced DKIM/SMTP dispatch, then verifies accepted_by_transport and an exact idempotent public replay after restart. Existing stale/suppressed message assertions and independent captured-wire signature verification remain. No production SMTP or deployment.

### Explicit single trusted proxy (#158)

By default forwarding headers remain ignored. Optionally set `EmailPublicApi__TrustedProxyAddress` to one canonical IP address of the immediate, independently secured reverse proxy. Only an HTTPS request from that exact peer may supply a single canonical `X-Forwarded-For` IP (no chains, ports, zone IDs or mapped addresses); missing or malformed input returns 400 before authentication. Direct clients cannot change their admission bucket using headers. TLS scheme, Host and connection identity never change; administrative endpoints do not use this option. Isolate the backend from untrusted access through the proxy address; overwrite rather than append forwarding headers. No general forwarded-header middleware.

### Local request work bound (#161)

Uploads have limits of their own ([above](#limits): 8 at once, 2 for a key and 4 for an organization, 5 minutes, a lowest rate). Each application process accepts at most 32 concurrent other public email API operations; excess requests return no-store 503 with Retry-After: 1 before database admission or body reading. Each accepted operation receives a linked cooperative 20-second deadline. A locally canceled operation returns 503; client disconnect cancellation propagates. Work that ignores cancellation retains its slot until completion. This is separate from durable per-peer and per-key quotas, not a distributed concurrency limit. On 503 or connection loss, retry submission with the exact same idempotency key and payload; a prior transaction may already have committed. Keep upstream limits and do not assume cancellation rolls back committed work.

### Aggregate operational telemetry (#165)

The `Rystem.CommunicationServices.PublicEmail` .NET Meter exposes request count (`rystem.email.api.requests`), active work (`rystem.email.api.active`) and duration in seconds (`rystem.email.api.duration`). The only tags are fixed `operation` (`submission`, `status`, `upload`) and bounded `outcome` categories; active work has operation only. `rystem.email.api.sending_refusals` counts messages the [sending limits or pause](#sending-limits-and-pause) refused, tagged only with `reason` (`paused`, `limit`, `too_many_recipients`). No path, message ID, IP, tenant, key, credential, payload or exception detail. Unexpected operation failures return generic no-store 503 with Retry-After; client cancellation propagates. A transaction might already be committed: retry with identical idempotency key and payload. Configure an independently secured telemetry collector if required; no public metrics endpoint, persistent metrics or exporter is installed. Other framework logging must be separately reviewed before production.
