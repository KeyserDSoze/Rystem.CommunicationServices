# Implementation Plan: Mail events and webhooks

**Branch**: `main` | **Feature Directory**: `specs/003-events-webhooks` | **Date**: 2026-12-24 | **Spec**: [spec.md](./spec.md)

## Summary

Add a transactional PostgreSQL event outbox written by the existing state-changing functions, a separate opt-in webhook dispatcher with signed requests and safe destinations, tenant administration in API and portal, and additive polling fields. The outbox foundation lands first because feature 002 writes to it.

**MVP**: event outbox and polling extension. **Later**: dispatcher, webhook administration, portal, redelivery and replay.

## Technical Context

**Language/Version**: .NET 11; SDK selected by `global.json`
**Primary Dependencies**: ASP.NET Core, Npgsql, `SocketsHttpHandler`, `System.Security.Cryptography`, DnsClient 1.8.0
**Storage**: PostgreSQL (events, endpoints, deliveries, attempts, encrypted secrets)
**Testing**: xUnit domain and PostgreSQL integration tests, loopback HTTPS receiver, Playwright
**Target Platform**: Linux containers; Docker/on-premises and Azure baseline
**Project Type**: Modular monolith with hosted worker
**Performance/Scale**: NEEDS CLARIFICATION (OQ-012); bounds in the spec are safety limits
**Constraints**: At-least-once, SSRF safety, payload minimization, tenant isolation, disabled by default

## Constitution Check

- [x] Domain boundaries are preserved: event types, signature and URL rules are pure; HTTP and SQL are adapters.
- [x] TDD and integration coverage are planned.
- [x] Tenant isolation and deny-by-default behavior are covered.
- [x] Secret encryption, payload minimization and retention are defined.
- [x] Uncertain mail outcomes have their own event and are never presented as delivery or failure.
- [x] ADRs and docs are listed in the tasks.

## Design and Research

### Event outbox

Tables (RLS, no direct runtime grants):

- `email_events`: tenant, event ID, type, message ID, recipient index, sequence, transport, attempt, SMTP code, enhanced status, reason, occurred at, dedupe key; unique `(tenant, dedupe_key)`.
- `email_event_sequences`: per message counter, locked by append.

`rystem_mail_event_append` (owner only, `SECURITY DEFINER`, fixed `search_path`) validates the type and codes, ignores a duplicate dedupe key, assigns the sequence, inserts the event and inserts one `pending` delivery for every `active` endpoint subscribed to the type. Fan-out in the same transaction is bounded by the 5-endpoint limit; a tenant with no endpoint only stores the event. Events have no foreign key to the outbox row, so they survive message deletion until their own retention.

Dedupe keys are derived from the change, for example `<message>:<ordinal>:<type>:<attempt>` or `<message>:<ordinal>:bounced`.

Producer mapping for the current outbox (before 002, recipients of one message share the outcome):

| Change | Event |
|---|---|
| Enqueue (not a duplicate) | `email.accepted` |
| Completion accepted | `email.relayed` per recipient |
| Completion uncertain, or lease recovery from `handing_off` | `email.uncertain` |
| Permanent failure, retry exhaustion, authorization or suppression denial | `email.failed` |
| Internal preparation retry | none |
| Temporary bounce recorded | `email.deferred` |
| Hard bounce recorded | `email.bounced` |

Feature 002 reuses the same function for direct outcomes (`delivered`, `deferred`, `bounced`) and complaints.

### Dispatcher (later)

`WebhookDispatchHostedService` in `Applications` (`MailEvents:WebhookDispatchEnabled`, runtime profile `Webhooks`, capability `ConnectionStrings:PostgresWebhookDispatch`). Functions: claim (round-robin by tenant, per-endpoint concurrency, `SKIP LOCKED`, 60-second lease), complete (attempt record, next attempt or terminal state, endpoint health and auto-disable), retention. A crash after sending leads to a resend of the same event ID, which receivers deduplicate. The body is rendered from the stored event with fixed property order, so retries are byte-identical; the recipient, when opted in and still retained, is the only joined value and is omitted once purged.

### Secrets

`IWebhookSecretProtector`: AES-256-GCM, versioned key `MailEvents:SecretKeyId` / `MailEvents:SecretKey`, associated data binds tenant, endpoint and secret ID. API encrypts; dispatcher decrypts. Missing key fails startup of an enabled capability.

### Safe HTTP

`SafeWebhookClient`: new resolution per attempt, every address checked with `PublicAddressPolicy` (002), `ConnectCallback` connects to the validated address, `UseProxy=false`, `AllowAutoRedirect=false`, `UseCookies=false`, pooled connection lifetime 0, TLS 1.2+, 10-second total timeout, response headers bounded and at most 4 KiB read. The same URL rules run at save time, which is advisory only.

### API

MVP: the public polling additions and the tenant-scoped `IMailEventReader` used by the 002 portal. Later: webhook administration.

Tenant admin (cookie session, CSRF on mutations), group `/api/admin/email/webhooks`:

| Method and path | Purpose |
|---|---|
| `GET ""` | List endpoints with state and health; no secrets |
| `POST ""` | Create; returns the secret once, `no-store` |
| `POST "/{id}"` | Update URL, types, `includeRecipient` (`expectedVersion`) |
| `POST "/{id}/enabled"` | Enable or disable |
| `POST "/{id}/delete"` | Delete and cancel pending deliveries |
| `POST "/{id}/test"` | Queue `webhook.test`; success activates a pending endpoint |
| `POST "/{id}/rotate-secret"` | `overlapHours` 0–168; returns the new secret once |
| `GET "/{id}/deliveries"` | Keyset page of deliveries and attempts, filter by state |
| `POST "/{id}/deliveries/{deliveryId}/redeliver"` | Queue one again |
| `POST "/{id}/replay"` | `from`, `to`, optional types |

Public API (bearer key, same ingress, budget and scoping as status):

- `GET /api/email/messages/{id}` adds `transport` and `recipients: [{index, state, attemptCount, smtpCode, enhancedStatus, reason, updatedAt}]`; recipient `state` is `pending`, `relayed`, `delivered`, `deferred`, `bounced`, `failed`, `uncertain` or `complained`.
- `GET /api/email/messages/{id}/events?after=<sequence>&limit=<1..100>` returns `{events:[...], nextAfter}` using the webhook payload shape without `recipient`.

The NGINX edge already forwards `/api` unchanged; the new public path needs the same request budget configuration as status.

### Portal (later)

`WebhookPanel.tsx`: list, create with one-time secret disclosure (as `KeyPanel.tsx`), types, opt-in, test, rotate, disable, delete, deliveries, redeliver, replay; EN/IT; secret cleared on navigation and never persisted.

## Project Structure

```text
src/backend/Domains/Mail/{MailEventType,MailEventPayload,WebhookSignature,WebhookUrlRules,WebhookRetrySchedule}.cs
src/backend/Business/Mail/{IWebhookEndpointStore,IWebhookDeliveryStore,IWebhookSecretProtector,IWebhookSender,IMailEventReader,WebhookEndpointService,WebhookDispatchService}.cs
src/backend/Infrastructures/Mail/{PostgresWebhookEndpointStore,PostgresWebhookDeliveryStore,PostgresMailEventReader,WebhookSecretProtector,SafeWebhookClient}.cs
src/backend/Infrastructures/Administration/AdministrationMigration*.cs
src/backend/Applications/Email/{WebhookEndpoints,WebhookDispatchHostedService,PublicEmailEndpoints}.cs
src/frontend/WebhookPanel.tsx
src/frontend/tests/webhooks.spec.ts
tests/backend/Domains.Tests/Mail/
tests/backend/Applications.Tests/Mail/
```

**Structure Decision**: paths above; no new host.

## Risks and Rollback

- Changing the state functions risks the core pipeline: migrate with tests from existing data, keep function signatures where possible and keep restricted-role validation green.
- No events are created for history before the migration; document it.
- Event growth: retention job and indexes by tenant and time; monitor backlog with aggregate counts only.
- External side effects cannot be recalled; disable dispatch to stop sending. Events keep accumulating and can be replayed.
- Do not roll back migrations destructively.

## Complexity Tracking

| Exception | Reason | Simpler alternative rejected because |
|---|---|---|
| SQL-level append function | Events must be atomic with state changes made inside SQL functions. | Publishing from application code can lose or invent events on crashes. |
