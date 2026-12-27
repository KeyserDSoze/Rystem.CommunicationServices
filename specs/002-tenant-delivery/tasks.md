# Tasks: Tenant-selected delivery

[Specification](spec.md) · [Plan](plan.md)

Each phase is committed only when green. Write the tests of a phase first, observe the expected failure and record it in `specs/evidenze.md`. New listeners and capabilities stay disabled by default. Phases 1–12 and the MVP external acceptance are the MVP; phases 13–16 are later. Phase 15 (complaints) is built.

**Cross-feature order**:

- 001 phase 4 (fingerprint v3) before phase 8; 001 phase 5 owns sender display names; 011 send phase before T038a–T039a.
- 001 phase 3 (HTML dispatch fix) before phase 4 here; 001 To/Cc/Bcc and content storage as they land.
- 003 phases 1–2 (mail event outbox) before phase 4; 003 phase 3 (event reader) before phase 5.
- 005 T012 (`IDnsLookup`) before phase 7 (if 005 has not landed it, create it at 005's paths); 005 phases 1–2 consume phase 7.
- 004 bounce-only MVP slice after `IFeedbackReportHandler` (phase 11) and before direct can be enabled.

# MVP

## Phase 1 — Baseline

The HTML dispatch fix (tasks T002–T003 of the first draft of this list) is done by commit `c3c3442` and owned by 001. The current T002–T003 are different tasks and remain open.

- [x] T001 Record the existing `Domains.Tests`, `Applications.Tests` and Playwright baseline in `specs/evidenze.md`, and confirm the 001 HTML dispatch tests (`c3c3442`) are green.

## Phase 2 — Transport configuration (002-US-01)

### Tests first

- [x] T002 [P] Add kind, allowed-kind, return-path mode and relay setting tests in `tests/backend/Domains.Tests/Mail/TransportConfigurationTests.cs` (002-AC-02, 002-AC-04).
- [x] T003 [P] Add address classification tests in `tests/backend/Domains.Tests/Mail/PublicAddressPolicyTests.cs` (002-AC-05).
- [x] T004 [P] Add credential round-trip, wrong owner/host/revision and tamper tests in `tests/backend/Applications.Tests/Mail/TransportCredentialProtectorTests.cs`.
- [x] T005 [P] Add PostgreSQL tests for isolation, revisions, migration defaults, platform relay precedence, roles and audit in `tests/backend/Applications.Tests/Mail/TransportConfigurationPersistenceTests.cs`.
- [x] T006 Add tenant and platform admin HTTP tests (authorization, CSRF, write-only password, connection test, errors) in `tests/backend/Applications.Tests/Mail/TransportAdminHttpTests.cs` (002-AC-01, 002-AC-19).

### Implementation

- [x] T007 Implement `src/backend/Domains/Mail/TransportKind.cs` and `PublicAddressPolicy.cs`.
- [x] T008 Implement `ITransportSelector`, `ITransportConfigurationStore`, `ITransportCredentialProtector` and `TransportConfigurationService` in `src/backend/Business/Mail/`.
- [x] T009 Add the policy, configuration and platform settings migration in `src/backend/Infrastructures/Administration/AdministrationMigration*.cs`; update `PostgresAdministratorStore.cs`, `TenantDatabase.cs`, `RuntimeDatabaseGuard.cs`.
- [x] T010 Implement `PostgresTransportConfigurationStore.cs`, `TransportCredentialProtector.cs` and `SafeSocketConnector.cs` in `src/backend/Infrastructures/Mail/`.
- [x] T011 Implement `src/backend/Applications/Email/TransportEndpoints.cs` and `DeliveryPlatformEndpoints.cs`, registered from `Administration/AdminEndpoints.cs`.

## Phase 3 — Portal for transports (002-US-01)

- [x] T012 [P] Add `src/frontend/tests/delivery.spec.ts` and `delivery-platform.spec.ts`: tenant mode selection, denied mode, platform relay, password never redisplayed, connection test, EN/IT.
- [x] T013 Implement `src/frontend/DeliveryPanel.tsx` and `DeliveryPlatformPanel.tsx`; update `api.ts`, `i18n.ts`, `PortalNavigation.tsx`, `App.tsx`.

## Phase 4 — Delivery units and per-recipient outcomes (002-US-02)

### Tests first

- [x] T014 [P] Add reply classification, aggregate status and retry/expiry tests in `tests/backend/Domains.Tests/Mail/DeliveryOutcomeTests.cs` and `RetryScheduleTests.cs` (002-AC-07).
- [x] T015 [P] Add migration tests from existing outbox data and unit creation per kind in `tests/backend/Applications.Tests/Mail/DeliveryMigrationTests.cs`.
- [x] T016 [P] Add claim/begin/complete/release, lease recovery, concurrent claim, revocation, suppression before and after first handoff and DNS-refresh-between-attempts tests in `tests/backend/Applications.Tests/Mail/DeliveryStoreTests.cs` (002-AC-09).
- [x] T017 Add enqueue tests for `transport_not_configured`, kind snapshot and replay after a selection change in `tests/backend/Applications.Tests/AdminHttpTests.cs` (002-AC-02, 002-AC-03). Store-level cases are in `Mail/DeliveryEnqueueTests.cs`.

### Implementation

- [x] T018 Implement `DeliveryOutcome.cs`, `SmtpReplyClassifier.cs`, `RetrySchedule.cs` in `src/backend/Domains/Mail/`.
- [x] T019 Add the delivery-unit migration (tables, claim/begin/complete/release, enqueue snapshot, status, retention, bounce recording, event append) with role guards. In schema 48; the event append is the triggers of schema 68 ([ADR 0272](../../adr/0272-mail-event-outbox.md)).
- [x] T020 Implement `src/backend/Business/Mail/IDeliveryStore.cs`, `IDeliveryTransport.cs`, `DeliveryService.cs` and `src/backend/Infrastructures/Mail/PostgresDeliveryStore.cs`.
- [x] T021 Move `Business/Email/OutboxDispatchService.cs`, `OutboxWorkerLifecycle.cs`, `EmailTransport.cs` and `Applications/Email/OutboxDispatchHostedService.cs` to units (`platform_relay`, using the portal platform relay when saved), keeping dispatch tests and the Postfix relay lab green.

## Phase 5 — Message list, status and test send (002-US-06)

- [x] T022 [P] Add list filtering, paging, detail redaction, isolation and event tests in `tests/backend/Applications.Tests/Mail/MessageAdminHttpTests.cs` (002-AC-26, 002-AC-27). Event tests are in this file, `MailEventProducerTests` and `MailEventReaderTests`.
- [x] T023 [P] Add test-send authorization, suppression, quota, rate limit, audit and same-pipeline tests in `tests/backend/Applications.Tests/Mail/PortalTestSendTests.cs` (002-AC-28).
- [x] T024 Add the query functions and test-send origin migration; implement `IMessageQueryStore.cs`, `PortalTestSendService.cs`, `PostgresMessageQueryStore.cs`. Delivered in schema 56 ([ADR 0265](../../adr/0265-portal-messages-and-test-send.md)).
- [x] T025 Implement `src/backend/Applications/Email/MessageAdminEndpoints.cs`.
- [x] T026 Add `src/frontend/tests/messages.spec.ts`, then implement `src/frontend/MessagesPanel.tsx` with navigation and EN/IT.

Open for 002-AC-27: the event timeline. No `IMailEventReader` exists until specification 003, so detail shows what delivery units and recipients record.

## Phase 6 — MailHost delivery role with relay transports (002-US-01)

- [x] T027 [P] Create `tests/backend/MailHost.Tests/MailHost.Tests.csproj` (or extend it) with role, disabled-by-default, kind filter and database capability tests in `DeliveryHostTests.cs`. Database capabilities are in `Applications.Tests/Mail/DirectDeliveryStoreTests.cs`.
- [x] T028 [P] Add `tests/backend/MailHost.Tests/ScriptedSmtpPeer.cs` and relay tests: partial `RCPT` rejection, auth failure, disconnect before and after data, no fallback (002-AC-01, 002-AC-03). The peer is the existing `FakeSmtpPeer`; the relay cases are in `Applications.Tests/Mail/RelayDeliveryTransportTests.cs` against the transport the host reuses, and `MailHost.Tests/DeliveryHostTests.cs` runs a host for relays.
- [x] T029 Create or extend `src/backend/MailHost/{MailHost.csproj,Program.cs,MailHostRole.cs}`; add to `Rystem.CommunicationServices.slnx` and `.github/workflows/ci.yml`.
- [x] T030 Implement `src/backend/MailHost/Delivery/RelayDeliveryTransport.cs`, `DeliveryConfiguration.cs`, `DeliveryHostedService.cs`; add the `mailhost` stage to `deploy/Dockerfile` and `deploy/compose.delivery.yml`. No `RelayDeliveryTransport`: relays reuse `MailKitEmailTransport` ([ADR 0268](../../adr/0268-direct-mx-delivery.md)).

## Phase 7 — Return path, sender readiness and headers (002-US-05)

### Tests first

- [x] T031 [P] Add return-path codec and DNS requirement matrix tests in `tests/backend/Domains.Tests/Mail/ReturnPathAddressTests.cs` and `SenderDnsRequirementsTests.cs` (002-AC-22).
- [x] T032 [P] Add readiness, staleness, `sender_domain_not_ready` and handoff recheck tests in `tests/backend/Applications.Tests/Mail/SenderReadinessTests.cs`, extending 005's `tests/backend/Applications.Tests/DnsLookupTests.cs` for A/AAAA/PTR and no-data versus non-existent results (002-AC-23). In `Mail/SenderReadiness{Service,Store}Tests.cs` and `DirectDeliveryStoreTests.cs`; A, AAAA, PTR and no-data were already covered by `DnsLookupTests.cs`.
- [x] T033 [P] Add envelope sender per mode, header set and DKIM coverage tests in `tests/backend/Applications.Tests/Mail/SenderAlignmentTests.cs` (002-AC-24). Schema 66: relay modes, header set, DKIM coverage and feedback for aligned relay units.

### Implementation

- [x] T034 Implement `ReturnPathAddress.cs`, `SenderDnsRequirements.cs` and `SenderReadinessService.cs` (over 005's `IDnsLookup`) with its migration. Schema 61.
- [x] T035 Apply return-path modes in the relay transport and dispatch path. Schema 66 (`rystem_delivery_return_path`); aligned needs the platform bounce host, and falls back to the sender address if that host is later removed.
- [ ] T036 Implement `SenderReadinessEndpoints.cs`; extend `src/frontend/tests/delivery.spec.ts`, then `DeliveryPanel.tsx` and `SenderPanel.tsx`. Open: the endpoints and the Delivery section cover direct delivery (`tests/direct-delivery.spec.ts`) and the return-path mode of relays (`tests/delivery.spec.ts`, `delivery-platform.spec.ts`); an aligned relay's return-path records appear in the domain DNS records panel; no relay warnings in `SenderPanel.tsx`.

## Phase 8 — Unsubscribe headers (002-US-05)

- [x] T037 [P] Add tests for every row of the v5 normalization table, pinned v5 vectors, unchanged v1–v3 vectors and composed/signed headers (002-AC-25). Done as v5 (4 is submitted mail since schema 64) in `Domains.Tests/Mail/UnsubscribeRequestTests.cs` and `Applications.Tests/Mail/UnsubscribeDeliveryTests.cs`.
- [x] T038 [P] Add one-click `POST`, non-mutating `GET`, unknown token, scope, `409 recipient_unsubscribed` and budget tests in `tests/backend/Applications.Tests/Mail/UnsubscribeHttpTests.cs`.
- [x] T039 Implement `Domains/Mail/UnsubscribeRequest.cs`, fingerprint v5 in `Domains/Email/EmailSubmission.cs`, the send contract in `PublicEmailEndpoints.cs`, composer, signer and transport header changes, the migration (starting from the latest enqueue definition), `IHostedUnsubscribeLinks.cs` and `UnsubscribeService.cs`.
- [x] T038a Add templated unsubscribe tests (`{{@unsubscribeUrl}}` in hosted and custom modes, `template-request.v2` vector, replay creates no token, concurrent first requests, link in body and headers, failed enqueue leaves no token) in `tests/backend/Applications.Tests/Mail/TemplatedUnsubscribeTests.cs` (002-AC-29).
- [x] T039a Implement the link step in 011's templated send flow and `Domains/Templates/TemplateRequestFingerprint.cs` v2.
- [x] T040 Implement `UnsubscribeEndpoints.cs`, the edge route in `deploy/nginx/`, and the unsubscribe list in `SuppressionPanel.tsx` with Playwright coverage.

## Phase 9 — Direct-MX engine (002-US-02)

### Tests first

- [x] T041 [P] Add fault injection at every phase of the ambiguity table, including process loss around the fence, in `tests/backend/MailHost.Tests/AmbiguityBoundaryTests.cs` (002-AC-09). Process loss around the fence is the lease recovery of `Applications.Tests/Mail/DeliveryStoreTests.cs`.
- [x] T042 [P] Add MX ordering, implicit MX, null MX, NXDOMAIN, SERVFAIL, bounds and family tests in `tests/backend/Domains.Tests/Mail/MxPlanTests.cs` (002-AC-06, 002-AC-10).
- [x] T043 [P] Add direct delivery tests: next-host fallback, STARTTLS present/absent/failed, injection before TLS, oversized reply, timeouts, `SIZE`, `4xx`/`5xx`, `5.1.1` suppression, non-public MX in `tests/backend/MailHost.Tests/DirectDeliveryTests.cs` (002-AC-06–08).

### Implementation

- [x] T044 Implement `src/backend/Domains/Mail/MxPlan.cs` over `IDnsLookup`.
- [x] T045 Implement `src/backend/MailHost/Delivery/DirectDeliveryTransport.cs` with per-attempt DKIM signing and aligned envelope sender.

## Phase 10 — Preflight, sending addresses and limits (002-US-03)

### Tests first

- [x] T046 [P] Add tests for each preflight check, inconclusive results, freshness, enablement refusal and recheck in `tests/backend/MailHost.Tests/PreflightTests.cs` with fake DNS, echo endpoint and peer (002-AC-13, 002-AC-20).
- [x] T047 [P] Add pool, warm-up, pause and node ownership tests in `tests/backend/Domains.Tests/Mail/WarmupScheduleTests.cs` and `tests/backend/Applications.Tests/Mail/IpPoolPersistenceTests.cs` (002-AC-12, 002-AC-15). The shared pool is every enabled address; there are no pool entities. Tests are in `WarmupScheduleTests.cs` and `DirectDeliveryStoreTests.cs`.
- [x] T048 [P] Add shared limit, cool-down, no-attempt-consumed and two-node kind filter tests in `tests/backend/MailHost.Tests/DeliveryLimitTests.cs` (002-AC-14, 002-AC-21). In `DirectDeliveryStoreTests.cs` and `DeliveryHostTests.cs`.
- [x] T049 Add platform HTTP tests for settings, preflight, pools and addresses in `tests/backend/Applications.Tests/Mail/DeliveryPlatformHttpTests.cs`. In `Mail/DirectAdminHttpTests.cs`; pools are not built.

### Implementation

- [x] T050 Add the pool, node, preflight and limit migration; implement `PostgresIpPoolStore.cs`, `PostgresPreflightStore.cs`, `PostgresDeliveryLimiter.cs`. In schema 61, `PostgresDirectPlatformStore.cs` and `PostgresDeliveryStore.cs`; no separate pool, preflight and limiter classes.
- [ ] T051 Implement `src/backend/MailHost/Delivery/PreflightRunner.cs`, source binding, EHLO, warm-up, pause and aggregate telemetry. Open: the delivery host logs aggregate outcomes but exports no metrics; the rest is done.
- [x] T052 Complete `DeliveryPlatformEndpoints.cs`; extend `src/frontend/tests/delivery-platform.spec.ts`, then `DeliveryPlatformPanel.tsx` (preflight results, addresses, static-address confirmation, enable). In `DirectPlatformPanel.tsx` with `tests/direct-delivery.spec.ts`.

## Phase 11 — Bounce recording (002-US-04)

Direct delivery cannot be enabled in production with this platform alone until this phase and the 004 listener exist: the bounce host check needs a server that accepts delivery reports.

- [x] T053 [P] Add `IFeedbackReportHandler` tests (recipient recognition, bounded DSN, token expiry, recipient restriction, idempotency, `5.1.1` suppression, events) in `tests/backend/Applications.Tests/Mail/FeedbackReportTests.cs` (002-AC-16, 002-AC-18). Events are asserted here; complaints (ARF) are phase 15.
- [x] T054 Implement `Business/Mail/IFeedbackReportHandler.cs`, `FeedbackReportService.cs`, `Infrastructures/Mail/PostgresReturnPathStore.cs` and the restricted functions.
- [x] T055 Add an end-to-end lab test (send, DSN to the 004 bounce listener, `bounced` state) once the 004 bounce-only slice is available, and the bounce host preflight probe against it. In `FeedbackIntakeTests` and `tools/e2e/`.

## Phase 12 — MVP lab, verification and documentation

- [ ] T056 Add `tools/smtp/run-direct-lab.sh` and fixtures under `tools/smtp/postfix/` (TLS, DKIM verification, deferred then accepted, permanent failure, DSN) and run it in CI (002-SC-005). Open: `tools/e2e` delivers directly to a local capture with TLS and DKIM verification; no Postfix lab with deferral, permanent failure and DSN.
- [ ] T057 Verify tenant isolation and redaction of payload, credentials, tokens and replies across API, portal, logs and metrics (002-SC-004). Open: isolation is tested per endpoint; there is no dedicated redaction test of logs.
- [x] T058 Write `docs/tenant-delivery.md` and `docs/direct-mx-operations.md` (Azure port 25, external host, PTR, SPF, preflight, warm-up, abuse, rollback); update `docs/public-email-api.md`, `docs/database-isolation.md`; add the delivery ADR. [ADR 0268](../../adr/0268-direct-mx-delivery.md).

## External acceptance — MVP (real infrastructure; keep open until evidence is recorded)

- [ ] T059 Confirm the Azure subscription type and run the portal preflight on the target delivery host; if port 25 is blocked, repeat on the external host with private database connectivity.
- [ ] T060 Configure PTR, EHLO, bounce host and SPF include DNS; verify inbound 25 to the bounce host from the Internet.
- [ ] T061 Send from relay and direct to controlled mailboxes at independent providers; record DKIM, SPF, DMARC alignment, TLS, `Return-Path` and unsubscribe header results (002-SC-007).
- [ ] T062 Receive a real remote DSN end to end.
- [ ] T063 Run the warm-up, blocklist monitoring and tenant pause drill.
- [ ] T064 Verify a real relay (authentication, `tools/smtp/verify-relay.py` negative control) and rotate its credential.

# Later

## Phase 13 — MTA-STS (002-AC-11)

- [ ] T065 [P] Add parsing, matching, fetch, cache and SSRF tests in `tests/backend/Domains.Tests/Mail/MtaStsPolicyTests.cs` and `tests/backend/Applications.Tests/Mail/MtaStsPolicyProviderTests.cs`.
- [ ] T066 Implement `MtaStsPolicy.cs`, `IMtaStsPolicyProvider.cs`, `MtaStsPolicyProvider.cs`, cache migration and enforcement in `DirectDeliveryTransport.cs`.

## Phase 14 — DANE

- [ ] T067 [P] Add TLSA matching, AD-flag, unusable record and lookup failure tests in `tests/backend/Domains.Tests/Mail/TlsaMatcherTests.cs` and `tests/backend/MailHost.Tests/DaneDeliveryTests.cs`.
- [ ] T068 Implement `TlsaMatcher.cs`, the TLSA record type in `IDnsLookup` (agreed with 005) and enforcement behind `EmailDelivery:DaneEnabled`.

## Phase 15 — Complaints (002-AC-17)

- [x] T069 [P] Add ARF tests: DKIM-verified allow-listed provider suppresses once; unsigned, invalid, unaligned or unlisted reports suppress nothing and emit no event. In `Applications.Tests/Mail/{AbuseReportReaderTests,FeedbackSignatureTests,ComplaintTests,ComplaintSchemaTests,FeedbackProviderHttpTests}.cs`, `Domains.Tests/Mail/{ComplaintRulesTests,SubmissionHeadersTests}.cs`, `MailHost.Tests/Smtp/FeedbackIntakeTests.cs` and the portal tests (002-FR-052).
- [x] T070 Implement ARF reading, report DKIM verification, the provider allow-list setting and complaint recording. Schema 74 ([ADR 0279](../../adr/0279-spam-complaints.md)): `MimeKitAbuseReportReader`, `MimeKitFeedbackSignatures`, `ComplaintService`.
- [ ] T073 [EXT] Register [feedback loops](../../docs/spam-complaints.md), list their signers and record a real complaint of each provider.

## Phase 16 — Dedicated pools and automatic pause

- [ ] T071 [P] Add dedicated assignment and threshold pause tests in `tests/backend/Applications.Tests/Mail/IpPoolPersistenceTests.cs`. Open: the pause and its tests are built by [015](../015-sending-limits/spec.md); dedicated assignment is not.
- [ ] T072 Implement assignment and automatic pause, with portal coverage in `delivery-platform.spec.ts`. Open: as T071.
