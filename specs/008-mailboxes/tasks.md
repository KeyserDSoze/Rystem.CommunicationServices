# Tasks: Tenant mailboxes

[Specification](spec.md) · [Plan](plan.md)

**Tests**: TDD is mandatory. Observe each test fail before implementing. Record evidence in `specs/evidenze.md`. Every phase ends green with mail flags off by default. The whole feature is after the MVP. Cross-feature order: [004 plan](../004-inbound-smtp/plan.md#cross-feature-phase-order).

## Baseline and decisions

- [x] T001 Record the current solution test baseline in `specs/evidenze.md` (not a Red phase).
- [ ] T002 Record owner decisions on the Proposed defaults in `specs/questioni-aperte.md` (OQ-004, OQ-006).
- [x] T003 Write `adr/NNNN-mailbox-model-and-mailbox-sending.md` (next free number). [ADR 0270](../../adr/0270-mailboxes-and-inbound-full-mode.md).

## Phase 1 — Contracts and pure rules (008-P1) [US1] [US2]

### Tests first

- [x] T004 [P] [US1] Failing address normalization, plus-tag, reserved name and resolution-order tests in `tests/backend/Domains.Tests/Mail/RecipientAddressTests.cs`. Resolution order is tested in `InboundStoreTests.cs`.
- [x] T005 [P] [US2] Failing folder name, depth, flag and keyword tests including hostile input in `tests/backend/Domains.Tests/Mail/MailboxNamingTests.cs`.
- [x] T006 [P] [US2] Failing UID set parsing and quota arithmetic tests (bounds, overflow) in `tests/backend/Domains.Tests/Mail/MailboxIdentifierTests.cs`. In `MailboxNamingTests.cs`.

### Implementation

- [x] T007 [US1] Implement `src/backend/Domains/Mail/Mailboxes/{RecipientAddress.cs,FolderName.cs,MessageFlags.cs,UidSet.cs,Quota.cs}`. In `Domains/Mail/Mailboxes/`.
- [ ] T008 [US1] Define `src/backend/Business/Mail/Mailboxes/{IRecipientDirectory.cs,IMailboxStore.cs,IMailAccess.cs,IMailboxSubmission.cs,IMailboxChangeFeed.cs,MailAccessContext.cs}`. Open: `IMailboxSubmission.cs` belongs to phase 7.

## Phase 2 — Schema, roles and directory (008-P2) [US1]

### Tests first

- [x] T009 [US1] Failing migration tests (empty and upgraded database, RLS on every table, role rejection when over-privileged) in `tests/backend/Applications.Tests/Mail/MailSchemaTests.cs`. In `MailboxMigrationTests.cs` and `DeploymentRoleProvisioningTests.cs`.
- [x] T010 [P] [US1] Failing directory tests (uniqueness, alias, catch-all, disabled, over quota, grace, cross-tenant) in `tests/backend/Applications.Tests/Mail/RecipientDirectoryTests.cs` (008-AC-02, 008-AC-03). In `InboundStoreTests.cs` and `MailAdminHttpTests.cs`.

### Implementation

- [x] T011 [US1] Add `AdministrationMigration<next>.cs` for directory tables, RLS and owner functions; update `PostgresAdministratorStore.cs`, `RuntimeDatabaseGuard.cs`, `RestoredDatabaseVerification.cs`.
- [x] T012 [US1] Implement `src/backend/Infrastructures/Mail/PostgresRecipientDirectory.cs`. As `PostgresInboundStore.cs` (`IInboundStore : IRecipientDirectory`).
- [x] T013 [US1] Document grants in `docs/database-runtime.md`.

## Phase 3 — Mailbox store (008-P3) [US2]

Requires 001 `IContentStore` and `IContentScanner`.

### Tests first

- [x] T014 [US2] Failing store tests for append, list, flags, copy, move, expunge, folders, special use and `\Recent` in `tests/backend/Applications.Tests/Mail/MailboxStoreTests.cs`.
- [x] T015 [US2] Failing randomized concurrency tests for UID, MODSEQ visibility, UIDVALIDITY and quota across two connections in `tests/backend/Applications.Tests/Mail/MailboxConcurrencyTests.cs` (008-AC-04, 008-AC-05, 008-AC-06). In `MailboxStoreTests.cs`, with two or more connections of one process.
- [x] T016 [P] [US2] Failing isolation tests (tenant, mailbox, missing context) in `tests/backend/Applications.Tests/Mail/MailboxIsolationTests.cs`. In `MailboxStoreTests.cs`.
- [x] T017 [P] [US2] Failing metadata extraction and malformed-MIME fuzz tests (deep nesting, huge headers, bad encodings) in `tests/backend/Applications.Tests/Mail/MessageMetadataFuzzTests.cs`. `MailMetadataTests.cs` and `MimeBoundsTests.cs`.
- [x] T018 [P] [US2] Failing change-feed tests (notify, lost listener, polling fallback) in `tests/backend/Applications.Tests/Mail/MailboxChangeFeedTests.cs`. In `MailboxStoreTests.cs`.

### Implementation

- [x] T019 [US2] Add store tables, RLS policies and delivery function in the next migration; update guards and `docs/database-runtime.md`.
- [x] T020 [US2] Implement `src/backend/Infrastructures/Mail/{PostgresMailboxStore.cs,MimeKitMessageMetadata.cs,PostgresMailboxChangeFeed.cs}`.
- [x] T021 [US2] Implement the whole-message scan gate (with tests for infected body text without attachment) for added content in `src/backend/Business/Mail/Mailboxes/MailboxAppendService.cs`. In `PostgresMailboxStore.AppendAsync`.

## Phase 4 — Admin API, domain onboarding, portal (008-P4) [US1]

### Tests first

- [x] T022 [US1] Failing admin HTTP tests (CRUD, grants, quota, audit, CSRF, cross-tenant, no content access) in `tests/backend/Applications.Tests/Mail/MailAdminEndpointTests.cs`. As `MailAdminHttpTests.cs`.
- [x] T023 [US1] Failing onboarding tests (preconditions, MX match/mismatch/foreign, DNS outage, grace, release refusal) in `tests/backend/Applications.Tests/Mail/InboundDomainTests.cs` (008-AC-01). In `MailAdminHttpTests.cs` and `InboundStoreTests.cs`.
- [x] T024 [P] [US1] Failing Playwright tests `src/frontend/tests/mail-domains.spec.ts` and `src/frontend/tests/mailboxes.spec.ts`. As `src/frontend/tests/mail.spec.ts`.

### Implementation

- [x] T025 [US1] Implement `src/backend/Business/Mail/Mailboxes/{MailAdministrationService.cs,InboundDomainService.cs}` using 005 verification and `IDnsLookup`, and implement `IDomainMailCapabilities` for inbound in `src/backend/Infrastructures/Mail/PostgresDomainMailCapabilities.cs`.
- [x] T026 [US1] Implement `src/backend/Applications/Mail/MailAdminEndpoints.cs` under `/api/admin/mail`, register in `AdminEndpoints.cs`, block release in `DomainRegistrationService.cs`/store.
- [x] T027 [US1] Include inbound domains in the DNS refresh worker and record last successful proof. The worker already refreshes every enabled claimed domain; a trigger records each proof.
- [x] T028 [US1] Implement `src/frontend/{MailDomainPanel.tsx,MailboxPanel.tsx,AliasPanel.tsx}`; update `PortalNavigation.tsx`, `App.tsx`, `api.ts`, `i18n.ts`.
- [x] T029 [US1] Link the 005 DNS plan (MX publication and drift) from the domain panel with confirmation. The domain panel opens the 005 DNS setup, which proposes the MX and asks for confirmation.

## Phase 5 — Search and rules (008-P5) [US3]

### Tests first

- [ ] T030 [P] [US3] Failing search tests (substring, headers, dates, flags, Unicode, short terms, disabled body index, injection strings) in `tests/backend/Applications.Tests/Mail/MailboxSearchTests.cs` (008-AC-08). Open: search is tested in `MailboxStoreTests.cs`; the body-index opt-out of 008-FR-022 is not built.
- [ ] T031 [P] [US3] Failing rule evaluation and bounds tests in `tests/backend/Domains.Tests/Mail/MailRuleTests.cs`.

### Implementation

- [x] T032 [US3] Add `pg_trgm` index and search text in the next migration; implement search in `PostgresMailboxStore.cs`.
- [ ] T033 [US3] Implement `src/backend/Domains/Mail/Mailboxes/MailRule.cs` and apply in delivery.

## Phase 6 — Mailbox REST API (008-P6) [US3]

Requires 009-P1.

### Tests first

- [ ] T034 [US3] Failing HTTP tests for every endpoint and every right, revocation, cursor stability, limits and safe download headers in `tests/backend/Applications.Tests/Mail/MailboxApiTests.cs` (008-AC-07).

### Implementation

- [ ] T035 [US3] Implement `src/backend/Applications/Mail/MailboxApiEndpoints.cs` under `/api/mail/v1`, runtime profile and flags in `RuntimeProfiles.cs`, NGINX location in `deploy/nginx/`.
- [ ] T036 [US3] Write `docs/mailbox-api.md`.

## Phase 7 — Sending as a mailbox (008-P7) [US4]

Requires 001, 002 and 003 delivery and event phases.

### Tests first

- [x] T037 [US4] Failing header policy and hostile-MIME tests in `tests/backend/Domains.Tests/Mail/SubmittedMessagePolicyTests.cs`.
- [x] T038 [US4] Failing enqueue, fence, suppression, rate, idempotency and API-key regression tests in `tests/backend/Applications.Tests/Mail/MailboxSubmissionTests.cs` (008-AC-09, 008-AC-10).
- [ ] T039 [US4] Failing tests for signing, dispatch of submitted MIME, `Sent` copy and local failure notice in `tests/backend/Applications.Tests/Mail/MailboxDispatchTests.cs` (008-AC-11). Partial: signing and dispatch are tested; no local failure notice.

### Implementation

- [x] T040 [US4] Additive outbox migration (principal kind, content kind) extending the 002 delivery functions; update the worker and delivery role guards and the retention function.
- [x] T041 [US4] Implement `src/backend/Business/Mail/Mailboxes/MailboxSubmissionService.cs` and `PostgresMailboxSubmissionStore.cs`.
- [x] T042 [US4] Extend `OutboxDispatchService.cs`, `EmailTransport.cs`, `DkimMimeSigner.cs`, `MailKitEmailTransport.cs` for submitted MIME without relaxing the API composed path.
- [ ] T043 [US4] Implement local delivery notice from 003 events and the send endpoint.

## Phase 8 — Retention and deletion (008-P8) [US5]

### Tests first

- [ ] T044 [US5] Failing clock-driven tests for Trash/Junk, age retention, hold, mailbox recovery, tombstones, quarantine expiry and content reference counting with fault injection in `tests/backend/Applications.Tests/Mail/MailRetentionTests.cs` (008-AC-12, 008-AC-13). Open: Trash/Junk, hold, deleted mailboxes and unreferenced content are tested (`MailMaintenanceTests.cs`); restore is not built, age retention and fault injection are not tested.

### Implementation

- [ ] T045 [US5] Add bounded maintenance functions and `src/backend/Applications/Mail/MailMaintenanceHostedService.cs` with its own profile and role. Open: built with its own role, but it runs in the administration process: there is no separate runtime profile.
- [ ] T046 [US5] Implement retention, restore and hold admin endpoints and portal controls; document backup/restore order in `docs/backup-recovery.md`. Open: hold and retention are in the portal; restore is not built.

## Phase 9 — Release gate (008-P9)

- [ ] T047 Cross-tenant and redaction sweep over all endpoints, logs and events. Open: isolation and redaction are tested for the admin API and inbound delivery, not as one sweep.
- [ ] T048 Measure large-folder list, search and delivery latency; record in evidence.
- [x] T049 Write `docs/mailboxes.md` and update `docs/security.md`.

## External acceptance (needs real infrastructure)

- [ ] T050 [EXT] Onboard a real test domain, verify MX publication and reception; verify each supported DNS provider write (with 005).
- [ ] T051 [EXT] Run retention, backup and restore drill on the target PostgreSQL and object storage, confirming `pg_trgm` availability.
- [ ] T052 [EXT] Send as a mailbox to major providers and verify DKIM/DMARC pass and failure notices.
