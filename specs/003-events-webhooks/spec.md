# Feature Specification: Mail events and webhooks

**Feature Directory**: `specs/003-events-webhooks`
**Created**: 2026-12-24
**Status**: Draft
**Input**: User-approved scope (polling plus webhooks for delivery, bounce and complaint outcomes; no open or click tracking), [ADR 0250](../../adr/0250-expanded-email-platform-scope.md), [ADR 0252](../../adr/0252-in-house-mail-servers-and-platform-decisions.md) and repository evidence

Values marked **Proposed default (review)** are sensible defaults chosen so work is not blocked.

## Release scope

| Release | Stories | Requirements |
|---|---|---|
| **MVP** | 003-US-01 (event outbox), 003-US-04 (polling recipient outcomes and events) | 003-FR-001–005, 021 (events), 023; 003-AC-01–03, 12, 13 |
| **Later** | 003-US-02 (signed webhooks), 003-US-03 (redelivery and replay) | 003-FR-006–020, 021 (attempts), 022, 024; 003-AC-04–11 |

Webhooks are not trivial (secrets, destination safety, dispatcher, portal) and follow the MVP. The event outbox is MVP because feature 002 writes to it and its portal message view reads it. `email.complained` is produced only when complaint processing (002, later) exists. **Proposed default (review)**: polling extension in the MVP.

## User Scenarios & Testing

### User Story 1 — Record every lifecycle change as an event (Priority: P1, MVP) [003-US-01]

As a sending application, I want each delivery, bounce and complaint change to be recorded exactly once so that polling and webhooks tell the same story.

**Why this priority**: The event outbox is the shared foundation for webhooks, polling and features 002, 004 and 008.
**Independent Test**: Drive the outbox through acceptance, transport acceptance, retry, failure, uncertainty and bounce in PostgreSQL and verify the events, their order per message, and that rolled-back or replayed operations create none.

**Acceptance Scenarios**

1. **[003-AC-01] Given** a state change, **when** its database transaction commits, **then** the matching event exists; **when** it rolls back, **then** no event exists.
2. **[003-AC-02] Given** the same outcome is applied twice (replayed DSN, repeated completion), **when** events are read, **then** only one event exists.
3. **[003-AC-03] Given** an ambiguous handoff, **when** it is recorded, **then** the event is `email.uncertain` and never `delivered` or `failed`.

### User Story 2 — Receive signed webhooks (Priority: P2, Later) [003-US-02]

As a tenant administrator, I want to register HTTPS endpoints and receive signed, retried notifications that my application can verify and deduplicate.

**Why this priority**: This is the agreed push channel.
**Independent Test**: Register a lab receiver, activate it, send events, verify signatures with the published algorithm, make it fail and recover, rotate the secret and replay.

**Acceptance Scenarios**

1. **[003-AC-04] Given** an active endpoint, **when** an event of a subscribed type occurs, **then** a `POST` with a verifiable signature arrives and a `2xx` marks it delivered.
2. **[003-AC-05] Given** the receiver times out or returns non-`2xx`, **when** retries run, **then** they follow the schedule with the same event ID and body and end as failed after the last attempt.
3. **[003-AC-06] Given** a secret rotation, **when** deliveries occur during the overlap, **then** each carries a signature valid with the old and the new secret; after expiry only the new one.
4. **[003-AC-07] Given** a URL that is not HTTPS, contains credentials, or resolves to a non-public address, **when** it is saved or delivered to, **then** it is refused and no request reaches that address.
5. **[003-AC-08] Given** another tenant's endpoint, event or delivery ID, **when** it is requested, **then** the response does not reveal its existence.

### User Story 3 — Inspect, redeliver and replay (Priority: P3, Later) [003-US-03]

As a tenant administrator, I want to see delivery attempts and resend events after fixing my receiver.

**Why this priority**: Receivers fail; recovery must not require support access.
**Independent Test**: Exhaust retries, redeliver one event and replay a time window through the API and portal.

**Acceptance Scenarios**

1. **[003-AC-09] Given** a failed delivery, **when** it is redelivered, **then** the same event ID and body are sent with a new timestamp and signature.
2. **[003-AC-10] Given** a time window within retention, **when** replay is requested, **then** matching events are queued once, within bounds and rate limits.
3. **[003-AC-11] Given** an endpoint failing continuously for the disable period, **when** the period elapses, **then** it is disabled, audited and visible in the portal.

### User Story 4 — Poll recipient outcomes and events (Priority: P1, MVP) [003-US-04]

As a sending application without a webhook receiver, I want the status API to show per-recipient outcomes and events.

**Why this priority**: Polling is the agreed complement and the reconciliation path for missed webhooks.
**Independent Test**: Compare polling results with delivered webhooks for the same message and verify key scoping.

**Acceptance Scenarios**

1. **[003-AC-12] Given** a message owned by the calling key, **when** its status and events are read, **then** recipient states and events are returned without addresses or payload, and existing fields are unchanged.
2. **[003-AC-13] Given** a foreign, revoked or unknown key or message, **when** read, **then** the response is indistinguishable from not found, as today.

### Edge Cases

- Event while the endpoint is pending, disabled, deleted or changed; endpoint created after the event.
- Receiver returns `3xx`, `410`, `429` with `Retry-After`, a huge or never-ending body, or closes early.
- DNS rebinding between validation and connection; a name with both public and private addresses.
- Secret rotated twice within the overlap; signing key for stored secrets unavailable.
- Dispatcher crash after the receiver processed the request but before the result was stored.
- Events delivered out of order; large backlog from one tenant; replay during live traffic.
- Payload purged (recipient no longer available) before a late delivery or replay.

## Requirements

### Functional Requirements

**Event outbox**

- **003-FR-001**: System MUST append mail events in the same database transaction as the state change that caused them, through one contract used by every producer.
- **003-FR-002**: Append MUST be idempotent per tenant and deduplication key, and MUST NOT fail the producer's transaction because of endpoint configuration or backlog.
- **003-FR-003**: System MUST support exactly the types in the catalog below; unknown types are rejected. New types are added only by amending this specification.
- **003-FR-004**: Each event MUST have a stable random ID and, for message events, a strictly increasing `sequence` per message.
- **003-FR-005**: Events MUST NOT contain subject, body, attachment data, credentials, tokens, reply or diagnostic text, or idempotency keys.

**Webhook endpoints**

- **003-FR-006**: Tenant administrators MUST be able to create, list, update, enable, disable, test, rotate the secret of and delete endpoints, with optimistic concurrency and audit. **Proposed default (review)**: at most 5 endpoints per tenant.
- **003-FR-007**: An endpoint MUST have a URL, a set of subscribed types (default all) and a state `pending`, `active` or `disabled`. **Proposed default (review)**: it becomes `active` only after a signed `webhook.test` receives `2xx`; changing the URL, or enabling a disabled endpoint, returns it to `pending`. Events that happen while an endpoint is not active are not queued for it; a replay recovers them.
- **003-FR-008**: Recipient addresses MUST be omitted from payloads unless the endpoint opts in (`includeRecipient`). **Proposed default (review)**: off.
- **003-FR-009**: Signing secrets MUST be generated by the server (32 random bytes), shown once, stored encrypted and never logged.

**Signing**

- **003-FR-010**: Every request MUST be signed exactly as defined in "Webhook request format".
- **003-FR-011**: Rotation MUST produce a new secret while the previous one keeps signing for an overlap. **Proposed default (review)**: 24 hours, selectable 0 (immediate revocation) to 168 hours; at most two valid secrets.

**Delivery**

- **003-FR-012**: Delivery MUST be at least once. Success is any `2xx` within the timeout; everything else, including `3xx`, is a failure. A `webhook.test` is attempted once. **Proposed default (review)**: timeout 10 seconds.
- **003-FR-013**: Retries MUST occur 5 s, 5 min, 30 min, 2 h, 5 h, 10 h, 14 h, 20 h and 24 h after the previous failure (10 attempts, about 75.6 h) with up to 10% added jitter. A `Retry-After` on `429` or `503` may lengthen a delay up to 24 h. **Proposed default (review)**.
- **003-FR-014**: No ordering is guaranteed. Consumers order by `sequence` per message and deduplicate by event ID.
- **003-FR-015**: An endpoint MUST be disabled after a `410` response, or after failing continuously for 5 days with no success; its pending deliveries are cancelled and can be replayed. **Proposed default (review)**.
- **003-FR-016**: Delivery MUST be fair between tenants and bounded per endpoint. **Proposed default (review)**: 4 concurrent requests per endpoint. Nothing is sent for a suspended organization; what waits is sent if it is active again while the event is kept. What one tenant has waiting MUST NOT slow the choice of what to send next for the others.

**Destination safety**

- **003-FR-017**: URLs MUST be absolute `https` with a DNS host name (no IP literal), no user information and no fragment, at most 2048 characters. **Proposed default (review)**: ports 443 and 8443 only. Names under `.svc`, `.local`, `.internal`, `.localhost` and `.home.arpa` are refused without being resolved.
- **003-FR-018**: Before each request the host MUST be resolved; if any resolved address is not publicly routable the request is refused; the connection is made to a validated address with normal certificate and name validation; redirects, proxies and cookies are disabled; the response read is bounded and discarded. Azure's platform address `168.63.129.16` counts as not publicly routable. The installation's own public names, addresses and ranges, configured by the deployment, MUST be refused too, also under another name.
- **003-FR-019**: Private destinations MAY be allowed only by an explicit lab setting that production startup rejects.

**Redelivery, retention and access**

- **003-FR-020**: Administrators MUST be able to redeliver one delivery and replay a time window to one endpoint. **Proposed default (review)**: at most 10,000 events per replay, one replay running per endpoint, at most 50,000 replayed deliveries in 24 hours per organization, and 10 tests, redeliveries and replays a minute per organization. A replay that does not fit what is left of the day queues nothing. Replayed deliveries that are cancelled MUST be removed, not kept.
- **003-FR-021**: Events and delivery attempt records MUST be deleted after 30 days. **Proposed default (review)**, aligned with payload retention ([ADR 0047](../../adr/0047-outbox-retention.md)).
- **003-FR-022**: Attempt records MUST contain only time, status code, duration and a fixed failure category.
- **003-FR-023**: The public status API MUST add transport and per-recipient states, and an events listing, under the same API key scope as current status ([ADR 0045](../../adr/0045-outbox-status.md)). Changes are additive.
- **003-FR-024**: Webhook dispatch MUST be disabled by default and use a dedicated restricted database capability.

## Event catalog

| Type | Scope | Meaning | `final` |
|---|---|---|---|
| `email.accepted` | message | Durably accepted by the API; not sent yet. | no |
| `email.relayed` | recipient | A relay accepted the message; delivery beyond it is unknown. | no |
| `email.delivered` | recipient | The recipient's mail server accepted it (direct), or a trusted DSN reports delivery. Not inbox placement. | no |
| `email.deferred` | recipient | Temporary failure reported by a peer or DSN; the service or remote will retry. | no |
| `email.bounced` | recipient | Permanent recipient failure, synchronous or by DSN. | yes |
| `email.failed` | recipient | Not delivered for another terminal reason (expired, authorization, suppression, policy, transport). | yes |
| `email.uncertain` | recipient | Handoff outcome unknown; the service will not retry. | no |
| `email.complained` | recipient | A correlated abuse report, DKIM-verified from an allow-listed provider, was received (002). | yes |
| `webhook.test` | endpoint | Activation or manual test. | yes |

`final: false` means a later event may still follow (for example `email.bounced` after `email.relayed`). `reason` is one of `mailbox_unknown`, `rejected`, `domain_invalid`, `null_mx`, `message_too_large`, `temporary`, `throttled`, `dns_unavailable`, `connection_failed`, `tls_policy`, `expired`, `authorization_denied`, `recipient_suppressed`, `transport_unavailable`, `handoff_unknown`, `complaint` or null.

## Webhook request format

This section is the contract for receivers and for the .NET client SDK (feature 010). It is compatible with the [Standard Webhooks](https://www.standardwebhooks.com/) symmetric `v1` scheme.

```text
POST <endpoint URL>
content-type: application/json; charset=utf-8
user-agent: Rystem-Webhooks/1
webhook-id: <event id>
webhook-timestamp: <integer seconds since Unix epoch, UTC, at this attempt>
webhook-signature: v1,<base64> [v1,<base64>]
```

- **Secret text**: `whsec_` followed by standard padded base64 of 32 random bytes. The HMAC key is the decoded 32 bytes, not the text.
- **Signed content**: the ASCII bytes of `webhook-id`, `.`, the exact `webhook-timestamp` header text, `.`, followed by the exact request body bytes (UTF-8, no BOM).
- **Signature**: `v1,` + standard padded base64 of `HMAC-SHA256(key, signedContent)`.
- **Header**: one signature per valid secret, newest first, separated by a single space.

**Verification**: (1) read the raw body before parsing; (2) reject if a header is missing or repeated, or if the timestamp differs from the receiver clock by more than 300 seconds; (3) compute the expected signature; (4) accept if any `v1` entry matches using a constant-time comparison, ignoring other version prefixes; (5) deduplicate by `webhook-id`; (6) require body `id` to equal `webhook-id`.

**Test vector** (secret A is bytes `00..1f`, secret B is bytes `20..3f`):

```text
webhook-id:        evt_0192f0c47a3e4c1a9b0e5d2f4a6b8c10
webhook-timestamp: 1798113600
body (one line, no trailing newline):
{"specVersion":"1","id":"evt_0192f0c47a3e4c1a9b0e5d2f4a6b8c10","type":"webhook.test","occurredAt":"2026-12-24T12:00:00Z","tenantId":"22222222-2222-4222-8222-222222222222","data":{}}
secret A: whsec_AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=
  -> v1,xIFw1pZoMA7Dt+TURk2V064AIa0BS15kTwmjHzHBFM8=
secret B: whsec_ICEiIyQlJicoKSorLC0uLzAxMjM0NTY3ODk6Ozw9Pj8=
  -> v1,rvNap0amUtosRufGpLcCS38KdlhnAZNzGuCFfnIieQM=
```

### Payload

```json
{
  "specVersion": "1",
  "id": "evt_0192f0c47a3e4c1a9b0e5d2f4a6b8c10",
  "type": "email.bounced",
  "occurredAt": "2026-12-24T12:00:00Z",
  "tenantId": "22222222-2222-4222-8222-222222222222",
  "data": {
    "messageId": "33333333-3333-4333-8333-333333333333",
    "sequence": 3,
    "recipientIndex": 0,
    "transport": "direct",
    "attempt": 1,
    "smtpCode": 550,
    "enhancedStatus": "5.1.1",
    "reason": "mailbox_unknown",
    "final": true
  }
}
```

`recipientIndex` is the zero-based position in the envelope recipient list: `recipients` (To), then `cc`, then `bcc` (feature 001). `transport` is `platform_relay`, `tenant_relay` or `direct`. `attempt`, `smtpCode`, `enhancedStatus` and `reason` may be null. `recipient` is present only when the endpoint opted in and the address is still retained. Message-level events omit recipient fields. Receivers MUST ignore unknown properties; a breaking change increments `specVersion`. The serialized body is at most 8 KiB.

### Key Entities

- **Mail event**: tenant, ID, type, message, recipient index, sequence, transport, codes, reason, time, deduplication key.
- **Webhook endpoint**: tenant, URL, types, recipient opt-in, state, encrypted secrets, version, health.
- **Webhook delivery**: event, endpoint, state (`pending`, `in_progress`, `succeeded`, `failed`, `cancelled`), attempts, next attempt, lease.
- **Delivery attempt**: bounded metadata of one request.

## Contracts

| Contract | Direction | Definition |
|---|---|---|
| Mail event outbox | owned; producers 002, 004, 008 | SQL function `rystem_mail_event_append(tenant_id, type, message_id, recipient_index, transport, attempt, smtp_code, enhanced_status, reason, dedupe_key)`, called only from other owner-defined functions inside their transaction; no runtime role can execute it directly. Type names and payload records are in `Domains/Mail`. |
| Webhook request format | owned; consumer 010 | The section above, including the test vector. |
| Event polling API | owned; consumer 010 | `GET /api/email/messages/{id}` and `.../events`. |
| `TransportKind` / `ITransportSelector` | needed from 002 | Kind recorded per delivery unit is copied into events. Before 002 it is `platform_relay`. |
| `PublicAddressPolicy` | needed from 002 | Public address classification for destination checks. |
| Feedback outcomes | needed from 002 (`IFeedbackReportHandler`, called by 004's listener) | DSN (MVP) and ARF (later) outcomes that produce `deferred`, `delivered`, `bounced`, `complained`. |
| `IMailEventReader` | owned, used by 002 portal | Tenant-scoped events of one message for administrators, in addition to the key-scoped public read. |

A producer outside the database functions (004, 008) adds its own owner-defined function that performs its change and calls the append function. Inbound or mailbox event types are not part of this catalog.

## Success Criteria

- **003-SC-001**: For every lifecycle test, events match the committed state with no missing or duplicated event.
- **003-SC-002**: The published test vector verifies in the server tests and in an independent verifier.
- **003-SC-003**: All destination-safety tests, including rebinding, send no byte to a non-public address.
- **003-SC-004**: A failing endpoint of one tenant does not delay another tenant's healthy endpoint.
- **003-SC-005**: With a healthy receiver, the first attempt starts within 30 seconds of commit in the lab. **Proposed default (review)**; not a production SLO.
- **003-SC-006**: Existing status API tests stay green.

## Assumptions and Boundaries

- No open, click or engagement tracking. No tenant-wide event feed over the public API; polling stays per message and per key.
- Delivery is at least once; exactly once processing is the receiver's responsibility through `webhook-id`.
- Webhooks are a notification channel; the status API is the reconciliation source within retention.
- No mutual TLS, static egress address guarantee, custom headers or payload transformation. **Proposed default (review)**.

## Existing Behavior and Gap

- Polling returns message state, attempt count, times, failure and bounce counts (`Applications/Email/PublicEmailEndpoints.cs`, `Business/Email/OutboxStatusService.cs`, `Infrastructures/Email/PostgresOutboxStatusStore.cs`, [ADR 0045](../../adr/0045-outbox-status.md)). No per-recipient state or events.
- State changes happen in restricted SQL functions (enqueue, claim/recovery, begin, complete, bounce record; `AdministrationMigration031.cs`–`038.cs`), so events must be appended there.
- Trusted DSN processing records only `5.1.1` failures and `4.x` delays ([ADR 0060](../../adr/0060-trusted-dsn-classification.md)); there is no complaint processing.
- There is no customer webhook, endpoint administration, secret storage for signing or outbound HTTP destination control.

## Open Questions for the Product Owner

To be tracked with OQ-010 in [`questioni-aperte.md`](../questioni-aperte.md); none blocks implementation.

1. May recipient addresses be sent to webhook endpoints (opt-in as proposed), or never?
2. Is 30 days of event and replay history enough for customers and compliant with privacy obligations?
3. Are inbound-mail or mailbox notifications (004/008) wanted as webhook events?
4. Do customers need a fixed egress address or mutual TLS for receivers?

## Verification

Scenarios 003-AC-01–13 map to [tasks](tasks.md). See [plan](plan.md) and record evidence in [`evidenze.md`](../evidenze.md).
