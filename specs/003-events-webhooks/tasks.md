# Tasks: Mail events and webhooks

[Specification](spec.md) · [Plan](plan.md)

Phases 1–3 are done (schema 68) and 4–9 too (schema 76); external acceptance (T034–T036) is open. Each phase is committed only when green. Write the tests of a phase first, observe the expected failure and record it in `specs/evidenze.md`. Migrations take the next free number.

**Release**: phases 1–3 are the MVP; phases 4–9 (webhooks) followed it.

**Cross-feature order**: phases 1–2 land before 002 phase 4; phase 3 lands before 002 phase 5. `PublicAddressPolicy` (002 T007) is needed before phase 4.

# MVP

## Phase 1 — Baseline and event contract

- [x] T001 Record the existing test baseline in `specs/evidenze.md`.
- [x] T002 [P] [003-US-01] Add catalog, payload shape, size bound and redaction tests in `tests/backend/Domains.Tests/Mail/MailEventTests.cs`.
- [x] T003 [003-US-01] Implement `src/backend/Domains/Mail/MailEventType.cs` and `MailEventPayload.cs`.

## Phase 2 — Transactional event outbox (003-US-01)

### Tests first

- [x] T004 [P] Add PostgreSQL tests for atomicity, rollback, deduplication, sequence under concurrency, isolation and no runtime execute right in `tests/backend/Applications.Tests/Mail/MailEventOutboxTests.cs` (003-AC-01, 003-AC-02).
- [x] T005 [P] Add producer tests for enqueue, completion, recovery, denial and bounce mapping in `tests/backend/Applications.Tests/Mail/MailEventProducerTests.cs` (003-AC-03).

### Implementation

- [x] T006 Add the event tables and `rystem_mail_event_append` in `src/backend/Infrastructures/Administration/AdministrationMigration*.cs`; update `PostgresAdministratorStore.cs`, `TenantDatabase.cs` and `RuntimeDatabaseGuard.cs`.
- [x] T007 Append events from the existing enqueue, claim/recovery, begin, complete and bounce functions in a further migration, keeping function signatures. Done with deferred triggers in the same migration 068 ([ADR 0272](../../adr/0272-mail-event-outbox.md)).
- [x] T008 Add 30-day event retention to the retention function used by `OutboxRetentionService`, with tests in `tests/backend/Applications.Tests/Mail/MailEventRetentionTests.cs`.

## Phase 3 — Polling extension and MVP verification (003-US-04)

- [x] T009 [P] Add HTTP tests for recipient states, events paging, key scoping, no addresses and unchanged existing fields in `tests/backend/Applications.Tests/Mail/MessageEventsHttpTests.cs` (003-AC-12, 003-AC-13).
- [x] T010 Add the key-scoped and tenant-administrator read functions and implement `Business/Mail/IMailEventReader.cs`, `Infrastructures/Mail/PostgresMailEventReader.cs`, with isolation tests in `tests/backend/Applications.Tests/Mail/MailEventReaderTests.cs`.
- [x] T011 Extend `src/backend/Applications/Email/PublicEmailEndpoints.cs` and its request budget; update `deploy/nginx/` rules if the route needs them.
- [x] T012 Verify event tenant isolation and absence of payload and addresses in logs; document events and polling in `docs/public-email-api.md` and `docs/database-isolation.md`, and add the event outbox ADR.

# Later (webhooks)

## Phase 4 — Signing and safe destinations (003-US-02)

- [x] T013 [P] Add the published test vector, rotation header and verification boundary tests in `tests/backend/Domains.Tests/Mail/WebhookSignatureTests.cs`.
- [x] T014 [P] Add URL rule and retry schedule tests in `tests/backend/Domains.Tests/Mail/WebhookUrlRulesTests.cs` and `WebhookRetryScheduleTests.cs`.
- [x] T015 [P] Add loopback HTTPS tests for private and mixed resolution, rebinding, redirects, proxy settings, timeout, huge body and TLS name in `tests/backend/Applications.Tests/Mail/SafeWebhookClientTests.cs` (003-AC-07).
- [x] T016 [P] Add secret protector round-trip and tamper tests in `tests/backend/Applications.Tests/Mail/WebhookSecretProtectorTests.cs`.
- [x] T017 Implement `WebhookSignature.cs`, `WebhookUrlRules.cs`, `WebhookRetrySchedule.cs` in `src/backend/Domains/Mail/`.
- [x] T018 Implement `Business/Mail/IWebhookSender.cs`, `IWebhookSecretProtector.cs`, `Infrastructures/Mail/SafeWebhookClient.cs`, `WebhookSecretProtector.cs`.

## Phase 5 — Endpoint administration (003-US-02)

- [x] T019 [P] Add persistence tests for limit, versions, rotation overlap, isolation and audit in `tests/backend/Applications.Tests/Mail/WebhookEndpointPersistenceTests.cs` (003-AC-06, 003-AC-08).
- [x] T020 [P] Add HTTP tests for authorization, CSRF, one-time secret, activation state and stable errors in `tests/backend/Applications.Tests/Mail/WebhookAdminHttpTests.cs`.
- [x] T021 Add the endpoint/delivery/attempt migration, including fan-out in the append function, with role guards.
- [x] T022 Implement `WebhookEndpointService.cs`, `PostgresWebhookEndpointStore.cs` and `src/backend/Applications/Email/WebhookEndpoints.cs`, registered from `Administration/AdminEndpoints.cs`.

## Phase 6 — Dispatcher (003-US-02)

- [x] T023 [P] Add claim fairness, concurrency, lease recovery, retry, `410`, auto-disable and retention tests in `tests/backend/Applications.Tests/Mail/WebhookDeliveryStoreTests.cs` (003-AC-05, 003-AC-11).
- [x] T024 [P] Add end-to-end tests with a loopback receiver (signature, byte-identical retry, recipient opt-in, purged recipient, activation) in `tests/backend/Applications.Tests/Mail/WebhookDispatchTests.cs` (003-AC-04).
- [x] T025 Implement `WebhookDispatchService.cs` and `PostgresWebhookDeliveryStore.cs` with its restricted role and functions.
- [x] T026 Implement `src/backend/Applications/Email/WebhookDispatchHostedService.cs`, add the `Webhooks` profile in `Administration/RuntimeProfiles.cs` with tests in `RuntimeProfilesTests.cs`, and aggregate telemetry.

## Phase 7 — Redelivery and replay (003-US-03)

- [x] T027 [P] Add redelivery, replay bounds, single running replay and isolation tests in `tests/backend/Applications.Tests/Mail/WebhookReplayTests.cs` (003-AC-09, 003-AC-10).
- [x] T028 Add delivery listing, redeliver and replay functions and endpoints in `WebhookEndpoints.cs` and `PostgresWebhookEndpointStore.cs`.

## Phase 8 — Portal (003-US-02, 003-US-03)

- [x] T029 Add `src/frontend/tests/webhooks.spec.ts` for create with one-time secret, test/activate, rotate, disable, deliveries, redeliver, replay, EN/IT and no secret in browser storage.
- [x] T030 Implement `src/frontend/WebhookPanel.tsx`; update `api.ts`, `i18n.ts`, `PortalNavigation.tsx`, `App.tsx`, `AuditPanel.tsx`.

## Phase 9 — Verification and documentation

- [x] T031 Verify the test vector and a lab delivery with an independent verifier script in `tools/webhooks/verify-signature.py`, run in `.github/workflows/ci.yml` (003-SC-002).
- [x] T032 Verify tenant isolation and absence of payload, addresses, secrets and URLs in logs and metrics.
- [x] T033 Write `docs/webhooks.md` (format, verification, ordering, deduplication, operations), update `docs/database-isolation.md` and add the webhook ADR.

## Phase 10 — Findings of the independent review

- [x] T037 Claim and count due deliveries through ranges of what is due, so that waiting ones slow nobody (`WebhookBacklogTests.cs`); send nothing of a suspended organization.
- [x] T038 Refuse hidden delimiters and cluster or local names in addresses and Azure's platform address at sending and in the chart's network policy; record a status under 100 as a failure.
- [x] T039 Refuse the installation's own names and addresses (`MailEvents:RefusedDestinations`), set by the chart and the installer.
- [x] T040 Count tests, resends and replays per organization, bound replayed deliveries per day, keep nothing of dropped replays and let retention keep up.
- [ ] T041 Start the sender with its own database login only; today it also holds `rystem_auth` and `rystem_tenant` (ADR 0281).

## External acceptance (real infrastructure; keep open until evidence is recorded)

- [ ] T034 Deliver to a public HTTPS receiver from the target environment and verify signature, retry and clock synchronization.
- [ ] T035 Verify deployed egress rules block private and metadata addresses independently of the application checks.
- [ ] T036 Verify secret-key custody, rotation, backup and restore in the target environment.
