# Tasks: IMAP, SMTP submission and mail authentication

[Specification](spec.md) · [Plan](plan.md)

**Tests**: TDD is mandatory. Observe each test fail before implementing. Record evidence in `specs/evidenze.md`. Every phase ends green with `Imap:Enabled=false` and `Submission:Enabled=false`. The whole feature is after the MVP. Cross-feature order: [004 plan](../004-inbound-smtp/plan.md#cross-feature-phase-order).

## Baseline and decisions

- [ ] T001 Record the current solution test baseline in `specs/evidenze.md` (not a Red phase).
- [ ] T002 Record owner decisions on the Proposed defaults in `specs/questioni-aperte.md` (OQ-007).
- [ ] T003 Write `adr/NNNN-mail-authentication-and-imap-capabilities.md` (next free number), including the token library choice. Open: [ADR 0271](../../adr/0271-mail-access-app-passwords-imap-and-submission.md) records what was built and [ADR 0273](../../adr/0273-mail-user-page-identity-providers-and-discovery.md) the token library; the IMAP capability ADR asked here is not written.

## Phase 1 — Authentication core (009-P1) [US1]

Requires 008-P2.

### Tests first

- [x] T004 [P] [US1] Failing app password format, digest and scope tests in `tests/backend/Domains.Tests/Mail/AppPasswordTests.cs` (009-AC-01).
- [x] T005 [P] [US1] Failing SASL `PLAIN`/`OAUTHBEARER`/`XOAUTH2` parsing and fuzz tests in `tests/backend/Domains.Tests/Mail/SaslMessageTests.cs`. The fuzzing of the two bearer formats was added after their code.
- [x] T006 [P] [US1] Failing token validation tests (issuer mix-up, audience, expiry, algorithms, unknown `kid`, size) and SSRF/outage tests in `tests/backend/Applications.Tests/Mail/TenantTokenValidatorTests.cs` (009-AC-02).
- [x] T007 [P] [US1] Failing PostgreSQL tests for role restriction, throttling across two instances and non-enumeration in `tests/backend/Applications.Tests/Mail/MailAuthenticationStoreTests.cs` (009-AC-03).
- [x] T008 [P] [US1] Failing admin and self-service endpoint tests (issue once, revoke, audit, CSRF, cross-tenant). In `MailAdminHttpTests.cs`, `MailIdentityHttpTests.cs`, `MailUserHttpTests.cs` and `MailUserOidcHttpTests.cs`.

### Implementation

- [x] T009 [US1] Implement SASL and app password primitives, in `src/backend/Domains/Mail/Authentication/`.
- [x] T010 [US1] Implement `src/backend/Business/Mail/Authentication/{MailAuthentication.cs,TokenValidation.cs}` and `Business/Mail/Users/`.
- [x] T011 [US1] Add credentials, identity provider, link and throttle tables with RLS and functions in migrations 064 and 069; update `RuntimeDatabaseGuard.cs`, `RestoredDatabaseVerification.cs`, `docs/database-runtime.md`.
- [x] T012 [US1] Implement `src/backend/Infrastructures/Mail/{PostgresMailCredentialStore.cs,Identity/OidcProviderClient.cs}`.
- [ ] T013 [US1] Implement `src/backend/Applications/Mail/{MailCredentialEndpoints.cs,MailIdentityProviderEndpoints.cs}` and the REST authentication handler used by 008-P6. Partial: administrator, identity and self-service endpoints; no REST handler, as 008 phase 6 is not built.
- [x] T014 [US1] Failing Playwright tests, then the app password and identity panels, the page of mail users, navigation and EN/IT strings (`tests/{mail-credentials,mail-identity,mail-user}.spec.ts`).
- [x] T051 [US1] (009-FR-032, OQ-031) Failing tests first in `tests/backend/Applications.Tests/Mail/AppPasswordNoticeTests.cs` and `src/frontend/tests/mail-credentials.spec.ts`; then the notice (`Domains/Mail/Mailboxes/AccessNotice.cs`, `AdministrationMigration065.cs`, `PostgresMailDirectory.cs`), its tenant-role grants and the portal statement.

## Phase 2 — IMAP grammar and session shell (009-P2) [US2]

Requires 008-P1.

### Tests first

- [x] T015 [P] [US2] Failing lexer, literal, command, sequence set, FETCH and SEARCH grammar tests in `tests/backend/Domains.Tests/Mail/ImapParserTests.cs`.
- [x] T016 [P] [US2] Failing modified UTF-7 and response-injection tests in `tests/backend/Domains.Tests/Mail/ImapEncodingTests.cs`.
- [x] T017 [P] [US2] Failing seeded fuzz and corpus tests (split buffers, huge literals, nesting) in `tests/backend/Domains.Tests/Mail/ImapParserFuzzTests.cs`, corpus in `Corpus/imap/`.
- [x] T018 [US2] Failing session tests for states, limits, timeouts, TLS and disabled default in `tests/backend/MailHost.Tests/Imap/ImapSessionTests.cs`.

### Implementation

- [x] T019 [US2] Implement `src/backend/Domains/Mail/Imap/`.
- [x] T020 [US2] Implement `src/backend/MailHost/Imap/{ImapSession.cs,ImapLimits.cs}` with `CAPABILITY`, `NOOP`, `LOGOUT`, `ID` and the `imap` role composition.

## Phase 3 — IMAP4rev1 core (009-P3) [US2]

Requires 008-P3 and Phase 1.

### Tests first

- [x] T021 [US2] Failing MailKit client tests for authentication and folder commands in `tests/backend/MailHost.Tests/Imap/ImapFolderTests.cs`.
- [x] T022 [US2] Failing tests for `FETCH` (envelope, structure, sections, partial), `STORE`, `COPY`, `EXPUNGE`, `\Recent` in `tests/backend/MailHost.Tests/Imap/ImapMessageTests.cs`.
- [x] T023 [P] [US2] Failing `SEARCH` and `APPEND` tests (quota, size, scan outcomes) in `tests/backend/MailHost.Tests/Imap/ImapSearchAppendTests.cs`.
- [x] T024 [P] [US2] Failing shared mailbox, read-only, revocation and storage-failure tests in `tests/backend/MailHost.Tests/Imap/ImapAccessTests.cs` (009-AC-04, 009-AC-08).
- [x] T025 [US2] Failing two-session consistency tests in `tests/backend/MailHost.Tests/Imap/ImapConcurrencyTests.cs` (009-AC-06).

### Implementation

- [x] T026 [US2] Implement `src/backend/Business/Mail/Imap/{SelectedFolderView.cs,ImapCommandService.cs}`.
- [x] T027 [US2] Implement command handlers in `src/backend/MailHost/Imap/Commands/` and authentication integration.

## Phase 4 — Extensions (009-P4) [US2]

Each task adds a capability only together with its passing tests.

- [x] T028 [US2] Tests then `IDLE` with notification fan-out and polling in `ImapIdleTests.cs` and `MailHost/Imap/IdleCommand.cs` (009-AC-05).
- [x] T029 [P] [US2] Tests then `UIDPLUS`, `MOVE`, `UNSELECT`, `SPECIAL-USE`, `CHILDREN`, `NAMESPACE` in `ImapExtensionTests.cs`.
- [ ] T030 [P] [US2] Tests then `QUOTA` (RFC 9208), `APPENDLIMIT`, `STATUS=SIZE` in `ImapQuotaTests.cs`. Partial: `QUOTA` and `APPENDLIMIT`; no `STATUS=SIZE`.
- [ ] T031 [US2] Tests then `ENABLE` and `CONDSTORE` in `ImapCondStoreTests.cs` (009-AC-07).
- [ ] T032 [US2] Tests then `QRESYNC`, including tombstone horizon fallback, in `ImapQResyncTests.cs`.
- [ ] T033 [US2] Tests then `LIST-EXTENDED`, `LIST-STATUS`, `ESEARCH`, `SEARCHRES`, `BINARY`, `UTF8=ACCEPT` and `IMAP4rev2` behavior in `ImapRev2Tests.cs`.

## Phase 5 — Submission (009-P5) [US3]

Requires 008-P7 and 004-P2.

### Tests first

- [x] T034 [US3] Failing session tests: TLS requirement, `AUTH` mechanisms, pipelining injection, bare LF, limits in `tests/backend/MailHost.Tests/Submission/SubmissionSessionTests.cs` (009-AC-11).
- [x] T035 [US3] Failing end-to-end tests: authorized and forbidden senders, suppression, rate, scan, enqueue failure in `tests/backend/MailHost.Tests/Submission/SubmissionDeliveryTests.cs` (009-AC-09, 009-AC-10).

### Implementation

- [x] T036 [US3] Implement `src/backend/MailHost/Submission/SubmissionProfile.cs`, `AUTH` handling and `submission` role composition with its restricted database capabilities.

## Phase 6 — Client discovery (009-P6) [US4]

- [x] T037 [US4] Failing tests for XML formats, request bounds, XML entity attacks and non-enumeration in `tests/backend/Applications.Tests/Mail/MailDiscoveryTests.cs` and `Domains.Tests/Mail/ClientAccessTests.cs` (009-AC-12).
- [x] T038 [US4] Implement `src/backend/Applications/Mail/MailDiscoveryEndpoints.cs`, the NGINX routes in `deploy/nginx/user-nginx.conf`, and `IDomainMailCapabilities` for submission, IMAP and autodiscovery so 005 shows and verifies the records.

## Phase 7 — Interoperability and release gate (009-P7)

- [ ] T039 Add `tools/mail-lab/run-imaptest.sh` running imaptest against two `imap` nodes and one PostgreSQL; add to `.github/workflows/ci.yml`.
- [ ] T040 Load, slow-client, pre-authentication flood and memory tests in `tests/backend/MailHost.Tests/Imap/ImapLoadTests.cs`; record node sizing.
- [x] T041 Redaction tests for IMAP, submission and authentication logs and telemetry.
- [ ] T042 [P] Meet the 007 host contract with tests and add `imap` and `submission` services to the 007 `deploy/compose.stack.yml`.
- [x] T043 Write `docs/imap.md`, `docs/mail-submission.md`, `docs/mail-authentication.md` with client setup and limits.
- [ ] T044 Independent security review of parsers and authentication. Partial: reviews by AI agents, not by a person; the last one covered the page of mail users and sign-in with identity providers.

## External acceptance (needs real infrastructure)

- [ ] T045 [EXT] Thunderbird: autoconfiguration, sync, search, move, drafts, send, idle.
- [ ] T046 [EXT] Outlook (desktop and mobile) and Autodiscover behavior; record versions and gaps.
- [ ] T047 [EXT] Apple Mail on macOS and iOS; record versions and gaps.
- [ ] T048 [EXT] Real identity providers (at least two) with token login from a configurable client. Tested with a synthetic provider only.
- [ ] T049 [EXT] Public endpoints with trusted certificates (006), DNS records (005) and external TLS scan.
- [ ] T050 Record deployment evidence in `specs/evidenze.md` before enabling either listener in production.
