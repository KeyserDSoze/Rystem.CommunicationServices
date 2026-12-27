# Tasks: Inbound SMTP (MX)

[Specification](spec.md) · [Plan](plan.md)

**Tests**: TDD is mandatory. Observe each test fail before implementing. Record evidence in `specs/evidenze.md`. Every phase ends green and leaves `Mx:Enabled=false` by default. Phase order across features is in [plan.md](plan.md#cross-feature-phase-order).

**MVP** = phases 1, 2 and 6 (bounce-only listener) and the MVP external acceptance. They need nothing from 008, 009, `IContentStore` or `IContentScanner`. Phase labels are referenced by 002 and 007 and are not renumbered; all other phases are after the MVP.

## Baseline and decisions

- [x] T001 Record the current solution test baseline in `specs/evidenze.md` (not a Red phase).
- [x] T002 Write `adr/NNNN-inbound-smtp-engine-and-feedback-trust.md` (next free number): strictness, extension stances, modes and handler seam, Internet feedback trust through the 002 handler. [ADR 0269](../../adr/0269-bounce-listener.md).
- [ ] T003 Record owner decisions on the Proposed defaults in `specs/questioni-aperte.md` (OQ-008).

# MVP — bounce-only listener

## Phase 1 — Grammar and bounded decoding (004-P1, MVP) [US2]

### Tests first

- [x] T004 [P] [US2] Failing command grammar tests (verbs, parameters, paths, source routes, literals, non-ASCII, limits) in `tests/backend/Domains.Tests/Mail/SmtpCommandParserTests.cs` (004-AC-05, 004-FR-004).
- [x] T005 [P] [US2] Failing data decoder tests: terminator, dot-unstuffing, every split-buffer position, bare CR/LF, NUL, long lines, size in `tests/backend/Domains.Tests/Mail/SmtpDataDecoderTests.cs`.
- [x] T006 [P] [US2] Failing seeded fuzz tests (random and mutated bytes: no exception, bounded allocation, never a second terminator) in `tests/backend/Domains.Tests/Mail/SmtpParserFuzzTests.cs` with vectors in `tests/backend/Domains.Tests/Mail/Corpus/smtp/`.

### Implementation

- [x] T007 [US2] Implement `src/backend/Domains/Mail/Smtp/{SmtpCommand.cs,SmtpCommandParser.cs,SmtpReply.cs,SmtpDataDecoder.cs,MailPath.cs}`.

## Phase 2 — Session engine and host (004-P2, MVP) [US2]

Requires the 002 `MailHost` project and the 006 `ICertificateSource` with file source.

### Tests first

- [x] T008 [US2] In `tests/backend/MailHost.Tests`, failing startup tests for the `mx` role: disabled by default, missing or unknown `Mx:Mode`, `Full` refused, missing dependencies or (production) certificate, no object store, scanner or mailbox needed in `FeedbackOnly` (`MxConfigurationTests.cs`).
- [x] T009 [US2] Failing session tests with a fake `IInboundMailHandler`: greeting, EHLO list, sequencing, `VRFY`/`EXPN`/`AUTH`/`BDAT`, pipelining, early pipelining, errors, timeouts with a fake clock in `tests/backend/MailHost.Tests/Smtp/SmtpSessionTests.cs` (004-AC-06, 004-AC-07). Timeouts are tested with short real ones, not a fake clock.
- [x] T010 [P] [US2] Failing STARTTLS tests (injection after command, state reset, TLS version, missing certificate) in `tests/backend/MailHost.Tests/Smtp/StartTlsTests.cs`.
- [x] T011 [P] [US2] Failing connection limit, unknown-recipient penalty and PROXY v2 trust/malformed tests in `tests/backend/MailHost.Tests/Smtp/ConnectionAdmissionTests.cs`.
- [x] T012 [P] [US2] Failing 007 host contract tests (port 2525, health, self-probe, drain) in `tests/backend/MailHost.Tests/Smtp/HostContractTests.cs`.

### Implementation

- [x] T013 [US2] Add the `mx` role to `src/backend/MailHost/{Program.cs,MailHostRole.cs}` and define `src/backend/Business/Mail/Inbound/IInboundMailHandler.cs`.
- [x] T014 [US2] Implement `src/backend/MailHost/Hosting/{TcpListenerService.cs,ConnectionLimiter.cs,ProxyProtocolReader.cs}` and health/drain (reuse what the 002 delivery role provides).
- [x] T015 [US2] Implement `src/backend/MailHost/Smtp/{SmtpSession.cs,SmtpProfile.cs,MessageBuffer.cs}` including the bounded buffer with encrypted ephemeral overflow (004-FR-027).

## Phase 6 — Bounce intake (004-P6, MVP) [US4]

Requires 002 phase 11 (T053–T054: `IFeedbackReportHandler` and its restricted functions).

### Tests first

- [x] T016 [P] [US4] Failing tests with a fake `IFeedbackReportHandler`: accept and refuse at `RCPT`, per-domain return-path hosts passed as received, one recipient, `postmaster`, reply for each result and for failures, unmodified bytes, size and buffer limits, nothing left behind in `tests/backend/MailHost.Tests/Smtp/FeedbackOnlyTests.cs` (004-AC-12–14, 004-AC-16).
- [x] T017 [US4] Failing PostgreSQL tests: `PostgresMx` executes only the 002 handler functions; a role with extra grants is rejected in `tests/backend/Applications.Tests/Mail/MxFeedbackRoleTests.cs`.
- [x] T018 [US4] Failing end-to-end test from SMTP through 002's implementation to `bounced` state, suppression and event, including the preflight probe, in `tests/backend/MailHost.Tests/Smtp/FeedbackIntakeTests.cs` (004-AC-15; coordinate with 002 T055). Also in `tools/e2e`; the same file covers a signed complaint sent to `fbl@` (004-AC-16).

### Implementation

- [x] T019 [US4] Implement `src/backend/Business/Mail/Inbound/FeedbackMailHandler.cs`.
- [x] T020 [US4] Compose `FeedbackOnly` with 002's handler in `src/backend/MailHost/Program.cs`, add `src/backend/Infrastructures/Mail/PostgresMxRoleGuard.cs`, document grants in `docs/database-runtime.md`.

### MVP gate

No mailbox, read path, retention, object storage or scanner is part of this gate (004-FR-042).

- [x] T021 [US4] Load, slow-client and memory-bound tests in `tests/backend/MailHost.Tests/Smtp/InboundLoadTests.cs`; record limits and node sizing.
- [x] T022 [US4] Redaction test capturing all logs and telemetry for full sessions in `tests/backend/MailHost.Tests/Smtp/RedactionTests.cs`.
- [ ] T023 [P] [US4] Provide the `mx` settings to 007 (007 T049) and add CI steps in `.github/workflows/ci.yml`. Open: the settings are in `docs/bounce-listener.md`, 007 T049 has not taken them; CI covers the new tests through the existing steps.
- [ ] T024 [P] [US4] Postfix peer lab (DSN delivery, TLS, retry on `4xx`, smuggling and relay probes) under `tools/mail-lab/`.
- [x] T025 [US4] Write `docs/bounce-listener.md` (configuration, DNS, certificate files, replies, limits, counters, rollback) and update `docs/security.md`.
- [ ] T026 [US4] Independent security review of parser and session; record findings and fixes. Open: only an AI review by a second agent was done; its findings were fixed (`specs/evidenze.md`).

## External acceptance — MVP (real infrastructure)

- [ ] T027 [EXT] Azure mail VM with static address, inbound 25 and bounce host DNS, operator certificate files: STARTTLS verified from the Internet with and without SNI.
- [ ] T028 [EXT] External open-relay and SMTP smuggling scans against the deployed listener.
- [ ] T029 [EXT] Real DSN from at least two major providers for a direct delivery (with 002 T062).
- [ ] T030 Record deployment evidence in `specs/evidenze.md` before enabling `Mx:Mode=FeedbackOnly` in production.

# After the MVP

## Phase 3 — Recipients and durable local delivery (004-P3) [US1]

Requires 001 `IContentStore`, 008-P2, 008-P3.

### Tests first

- [x] T031 [US1] Failing use-case tests: directory outcomes, open-relay matrix, postmaster, null sender, one-tenant rule, quota, suspension, feedback precedence in `tests/backend/Applications.Tests/Mail/InboundRecipientTests.cs` (004-AC-02). In `InboundStoreTests.cs` and `MailHost.Tests/Smtp/InboundDeliveryTests.cs`.
- [x] T032 [US1] Failing PostgreSQL tests: `PostgresMx` has no table grants, atomic multi-mailbox commit, rollback on failure, content row before object, tenant isolation in `tests/backend/Applications.Tests/Mail/InboundAcceptanceStoreTests.cs`. In `InboundStoreTests.cs`.
- [ ] T033 [US1] Failing end-to-end tests with MailKit client: success, trace headers, alias, catch-all, loop limits, storage/database outage, disconnect before reply in `tests/backend/MailHost.Tests/Smtp/InboundDeliveryTests.cs` (004-AC-01, 004-AC-03, 004-AC-04). Open: success, trace headers, alias, catch-all, loops and storage and database failures are in `InboundDeliveryTests.cs`; a disconnect before the reply is not tested.

### Implementation

- [x] T034 [US1] Implement `src/backend/Business/Mail/Inbound/{MailboxMailHandler.cs,InboundTransactionService.cs,IInboundAcceptanceStore.cs}`, `src/backend/Domains/Mail/Smtp/TraceHeaders.cs`. `InboundTransactionService` is part of `MailboxMailHandler.cs`; the port is `IInboundStore.cs`.
- [ ] T035 [US1] Add `AdministrationMigration<next>.cs` (owner functions for `mx`, inbound policy, rate and greylist tables with RLS), update `RuntimeDatabaseGuard.cs` and `RestoredDatabaseVerification.cs`. Open: schema 63 has the `mx` functions, policy and rate tables; no greylist.
- [x] T036 [US1] Implement `src/backend/Infrastructures/Mail/PostgresInboundStore.cs` with role validation per mode; wire `Full` mode in `src/backend/MailHost/Program.cs`.
- [x] T037 [US1] Document role grants in `docs/database-runtime.md`.

## Phase 4 — SPF, DKIM, DMARC, ARC (004-P4) [US3]

Requires 005 `IDnsLookup` (005 T012); no DNS port or lookup work is added here. Tests fake its four outcomes.

### Tests first

- [x] T038 [P] [US3] Failing SPF tests (mechanisms, macros, lookup and void limits, temp/perm errors) in `tests/backend/Applications.Tests/Mail/SpfEvaluatorTests.cs`. As `Domains.Tests/Mail/SpfReceiverTests.cs`.
- [x] T039 [P] [US3] Failing DMARC parsing, alignment, organizational domain and disposition tests in `tests/backend/Domains.Tests/Mail/DmarcPolicyTests.cs` (004-AC-08, 004-AC-09).
- [ ] T040 [P] [US3] Failing DKIM/ARC verification tests (valid, altered, `l=`, too many signatures, key errors, trusted sealer) in `tests/backend/Applications.Tests/Mail/SenderAuthenticationTests.cs`. Open: DKIM is tested in `SenderAuthenticationTests.cs`; ARC is not built.

### Implementation

- [x] T041 [US3] Implement `src/backend/Domains/Mail/Auth/{SpfRecord.cs,DmarcRecord.cs,DmarcEvaluation.cs,AuthenticationResults.cs}`. In `Domains/Mail/Auth/Policy.cs`.
- [x] T042 [US3] Implement `src/backend/Business/Mail/Inbound/SpfEvaluator.cs` and `src/backend/Infrastructures/Mail/MimeKitSenderAuthentication.cs`; apply disposition and headers in `InboundTransactionService.cs`.

## Phase 5 — Abuse controls, scanning, quarantine (004-P5) [US3]

Requires 001 `IContentScanner`; portal work requires 008-P4.

### Tests first

- [x] T043 [P] [US3] Failing score and threshold tests in `tests/backend/Domains.Tests/Mail/SpamScoreTests.cs`.
- [ ] T044 [P] [US3] Failing DNSBL (IPv4/IPv6, error codes, timeout), greylisting and tenant rate tests in `tests/backend/Applications.Tests/Mail/InboundAbuseControlTests.cs`. Open: DNS block list and rate are tested; greylisting is not built.
- [ ] T045 [P] [US3] Failing whole-message scan tests (`off`, `required` with clean/infected/unavailable, infected body text without attachment, clamd limits below 80M fail readiness) in `tests/backend/MailHost.Tests/Smtp/InboundScanTests.cs` (004-AC-10). Open: scan outcomes are tested in `InboundDeliveryTests.cs`; readiness does not check clamd or its limits.
- [ ] T046 [P] [US3] Failing quarantine API tests (tenant isolation, CSRF, audit, release, delete, expiry, no body) in `tests/backend/Applications.Tests/Mail/QuarantineAdminTests.cs` (004-AC-11).
- [ ] T047 [P] [US3] Failing Playwright test `src/frontend/tests/quarantine.spec.ts`.

### Implementation

- [ ] T048 [US3] Implement `src/backend/Domains/Mail/Auth/SpamScore.cs` and `src/backend/Infrastructures/Mail/{DnsBlockList.cs,PostgresGreylistStore.cs}`. Open: score and block list are built; greylisting is not.
- [ ] T049 [US3] Integrate the whole-message scanner gate and dispositions in `InboundTransactionService.cs`. Open: the gate is in `MailboxMailHandler.cs`; there is no quarantine disposition.
- [ ] T050 [US3] Implement quarantine store, `src/backend/Applications/Mail/QuarantineEndpoints.cs`, inbound policy endpoints; expiry is recorded here and enforced by the 008-P8 maintenance worker. Open: only the policy (mail settings) is built.
- [ ] T051 [US3] Implement `src/frontend/QuarantinePanel.tsx`, update `PortalNavigation.tsx`, `api.ts`, `i18n.ts` (EN/IT).

## Phase 7 — Full mode release gate (004-P7)

Requires 006 certificates and 008 inbound domain onboarding.

- [ ] T052 Repeat load, memory and redaction tests for `Full` mode; record sizing with scanner and storage. Open: redaction is tested; no load or memory test of `Full` mode.
- [ ] T053 Extend the Postfix peer lab to mailbox delivery.
- [ ] T054 Write `docs/inbound-smtp.md` and update `docs/security.md`; independent security review of the new paths. Open: [inbound mail](../../docs/inbound-smtp.md) and security notes are written; no independent review.

## External acceptance — Full mode (needs real infrastructure)

- [ ] T055 [EXT] Test domain with MX: receive from at least two major providers with TLS.
- [ ] T056 [EXT] Operate with selected DNSBL services under their usage terms; review false positives.
- [ ] T057 Record deployment evidence in `specs/evidenze.md` before enabling `Mx:Mode=Full` in production.
