# Tasks: Outbound email content, addressing and attachments

[Specification](spec.md) · [Plan](plan.md)

Tests come first in every phase: add them, observe the expected failure, implement, refactor. Each phase ends with the full solution (and, where the portal changes, Playwright) green, evidence in `specs/evidenze.md`, and can be committed on its own. New capabilities stay disabled by default.

HTML implementation and green regression evidence are recorded, but the endpoint/MIME tests did not execute to an expected red result before implementation because the initial build stopped on nullable compiler errors; this TDD evidence gap is not claimed as a complete Red → Green cycle.

T013–T023 of the previous revision were never executed and are superseded by T024 onwards.

**Order**: MVP phases 3–7 come first; feature 011 (templates) and feature 002 (relay and direct-MX) are also MVP, and 011's send phase follows phases 4 and 6 here. Phases 8–14 are Later and start after the MVP release gate (T046) unless the product owner reorders them. `T005b` belongs to phase 9.

## Phase 1 (history) — Decisions and baseline

- [x] T001 Record actual baseline results for `Domains.Tests` and `Applications.Tests` in `specs/evidenze.md`; verified 2026-12-23 with `dotnet test Rystem.CommunicationServices.slnx -c Release --no-restore` (537 passed, 2 skipped) using .NET SDK 11.0.101 and ephemeral PostgreSQL 17 Alpine. This is a baseline, not a Red phase.
- [x] T002 Resolve OQ-001: staged-upload authorization, binding, expiry, retry and cleanup are specified in [spec.md](spec.md#staged-upload-later) (2026-12-24); several values are proposed defaults awaiting review.
- [x] T003 Resolve OQ-002: platform ceiling 50 MB and 20 attachments, tenants may lower (product owner, 2026-12-24, ADR 0252).
- [x] T004 Resolve OQ-003/OQ-014: object storage with PostgreSQL metadata, ClamAV `off`/`required`, unavailable refused as retryable (ADR 0252). Retention, deletion and backup behavior (OQ-004) are specified as proposed defaults; privacy/operations sign-off is T120.
- [x] T005a Record the HTML-only contract, schema 38 and v1/v2 fingerprint compatibility in [ADR 0251](../../adr/0251-outbound-html-content-and-fingerprint.md).

## Phase 2 (history) — User Story 1: rich content

### Tests first

- [x] T006 [US1] Add domain tests in `tests/backend/Domains.Tests/EmailSubmissionTests.cs` for plain, HTML and combined content, normalization, strict Unicode, limits, immutability and redacted serialization. The new API initially failed to compile because the HTML overload/property did not exist.
- [ ] T007 [US1] Endpoint coverage for HTML-only and changed-HTML idempotency is green in `AdminHttpTests`; record an observed endpoint-specific red run before closing the strict TDD gate.
- [ ] T008 [US1] MIME tests independently parse text/HTML alternatives and HTML-only content and now pass; record an observed MIME-specific red run before closing the strict TDD gate.

### Implementation

- [x] T009 [US1] Implement the versioned domain content and fingerprint contract in `src/backend/Domains/Email/EmailSubmission.cs`, retaining existing text-only behavior and v1 replay compatibility.
- [x] T010 [US1] Implement strict request parsing and stable error mapping in `src/backend/Applications/Email/PublicEmailEndpoints.cs`.
- [x] T011 [US1] Implement standards-compliant MIME alternatives in `src/backend/Infrastructures/Email/MimeKitEmailComposer.cs`, preserving envelope and DKIM invariants.
- [x] T012 [US1] Run domain/API/MIME and full solution regression tests, refactor and record command, environment and result in `specs/evidenze.md`.

## Phase 3 — MVP: fix HTML dispatch

Committed and pushed as `c3c3442` (2026-12-24). Feature 002 and 011 dependencies on this phase refer to this fix; do it only here.

- [x] T024 [US1] Add tests in `tests/backend/Applications.Tests/MailKitEmailTransportTests.cs` showing that signed HTML-only and `multipart/alternative` messages make the transport connect to a synthetic listener (red observed for both HTML variants), and that altered MIME structures are refused before connection (001-SC-001). The refusal cases had no separate red run. After the fix the class reported 15 passed.
- [x] T025 [US1] Restrict `MatchesEnvelope` in `src/backend/Infrastructures/Email/MailKitEmailTransport.cs` to the exact composer shapes (plain, HTML, or plain then HTML in `multipart/alternative`), base64 and UTF-8 only. Full suite: Domains 116 passed; Applications 429 passed, 2 skipped, 0 failed.
- [x] T026 [US1] Add HTML and alternative cases to `tests/backend/Applications.Tests/SmtpTlsAcceptanceTests.cs` and `tools/dkim/verify-fixtures.py`; the six SMTP TLS lab cases ran locally with independent DKIM verification. Correction recorded in ADR 0251.
- [x] T026a [US1] Observe a green CI run, run `tools/smtp/run-postfix-lab.sh`, and record revision, commands and results in `specs/evidenze.md`. No real relay has been tested (see T045).

## Phase 4 — MVP: Cc, Bcc, Reply-To and fingerprint v3 [US3]

Implemented and verified locally on 2026-12-24 (ADR 0253, schema 39); red and green runs are in `specs/evidenze.md`. CI is pending, so issue #282 stays open.

Fingerprint numbers follow the [single version sequence](spec.md#idempotency-fingerprint-versions): v3 here, v4 reserved for feature 002 unsubscribe.

### Tests first

- [x] T027 [US3] In `tests/backend/Domains.Tests/EmailSubmissionTests.cs`: role lists, total 20 and Reply-To 5 bounds, cross-list duplicates, pinned v1/v2 vectors unchanged, pinned v3 vectors with an empty attachment list, role changes change the digest (001-FR-006, 001-FR-012).
- [x] T028 [US3] In `tests/backend/Applications.Tests/MimeKitEmailComposerTests.cs`, `DkimMimeSignerTests.cs` and `MailKitEmailTransportTests.cs`: Cc/Reply-To headers, no Bcc anywhere in bytes, envelope includes all recipients.
- [x] T029 [US3] In `tests/backend/Applications.Tests/AdminHttpTests.cs`: strict parsing of the new members, replay/conflict, suppression of a Cc and of a Bcc address at enqueue and before handoff, bounce on a Bcc recipient, replay of a pre-upgrade row, payload purge of `reply_to`, upgrade from schema 38.

### Implementation

- [x] T030 [US3] Write the MVP ADR (next free number in `adr/`) for address roles, fingerprint v3, sender display name and the OpenAPI description; implement address roles and v3 in `src/backend/Domains/Email/EmailSubmission.cs`.
- [x] T031 [US3] Add `src/backend/Infrastructures/Administration/AdministrationMigration<next>.cs` (`to_count`, `cc_count`, `reply_to`, fingerprint version 3 constraints, enqueue/claim/retention functions) and update `PostgresAdministratorStore.cs`, `PostgresEmailOutboxStore.cs` and `PostgresOutboxWorkerStore.cs` including their grant guards.
- [x] T032 [US3] Update parsing in `src/backend/Applications/Email/PublicEmailEndpoints.cs`, envelope in `src/backend/Business/Email/EmailTransport.cs`, composer and transport validation in `src/backend/Infrastructures/Email/`.
- [x] T033 [US3] Update `docs/public-email-api.md`, `docs/email-submission.md` and `docs/database-runtime.md`; record evidence.
- [x] T098 [US3] Fix DKIM signing and the relay check for senders on internationalized (`xn--`) domains in `src/backend/Infrastructures/Email/DkimMimeSigner.cs` and `MailKitEmailTransport.cs`; cover composition, signing and transport in `MailKitEmailTransportTests.cs`, and add the `smtp-idn` TLS lab case (found after phase 4).

## Phase 5 — MVP: sender display name [US5]

Implemented and verified locally on 2026-12-24 (schema 40); red and green runs are in `specs/evidenze.md`. `SenderIdentity` is unchanged: the name and its profile version are on `StoredSender`, because they take no part in eligibility. CI is pending, so issue #282 stays open.

Feature 002 T035 also mentions the display name; it is owned here, so do it once.

### Tests first

- [x] T034 [US5] Add `tests/backend/Domains.Tests/SenderDisplayNameTests.cs`: NFC, trimming, length, controls, bidirectional controls, `@ < >` (001-FR-022).
- [x] T035 [US5] In `tests/backend/Applications.Tests/SenderPersistenceTests.cs` and `AdminHttpTests.cs`: create/set/clear, CSRF, tenant isolation, `profileVersion` conflict, audit, unchanged `version`, queued message dispatched with the accepted name after a rename, purge, upgrade and restricted grants (001-FR-023).
- [x] T036 [US5] In `MimeKitEmailComposerTests.cs`, `MailKitEmailTransportTests.cs` and `DkimMimeSignerTests.cs`: ASCII, non-ASCII, quoted and long names on the wire with a valid signature and unchanged envelope.
- [x] T037 [P] [US5] Add `src/frontend/tests/senders.spec.ts`: create with name, rename, clear, rejected input, conflict, `en`/`it`; keep `tests/tenant.spec.ts` green.

### Implementation

- [x] T038 [US5] Add `src/backend/Domains/Email/SenderDisplayName.cs`; extend `SenderIdentity.cs` and `src/backend/Business/Email/ISenderStore.cs`.
- [x] T039 [US5] Add the migration (`display_name`, `profile_version`, `from_display_name`, audit action, enqueue/claim/retention), update `PostgresSenderStore.cs`, `PostgresOutboxWorkerStore.cs`, `TenantDatabase.cs` and `SenderEndpoints.cs`; compose the name in `MimeKitEmailComposer.cs`.
- [x] T040 [US5] Update `src/frontend/SenderPanel.tsx`, `api.ts` and `i18n.ts`; update `docs/sender-administration.md` and `docs/database-runtime.md`; record evidence.

## Phase 6 — MVP: OpenAPI description [US6]

Implemented and verified locally on 2026-12-24; evidence in `specs/evidenze.md`. The validator step has not run in CI yet.

- [x] T041 [US6] Add failing `tests/backend/Applications.Tests/OpenApiContractTests.cs`: served only when enabled, HTTPS, no admin routes, operations, request properties, limit values, response codes and error codes matching the host (001-FR-024, 001-FR-025).
- [x] T042 [US6] Add `src/backend/Applications/Email/openapi/email-v1.json`, embed it in `src/backend/Applications/Applications.csproj`, map `GET /api/email/openapi.json` in `PublicEmailEndpoints.cs`, add the exact location to `deploy/nginx/nginx.conf` and extend `tools/containers/run-edge-smoke.sh`.
- [x] T043 [US6] Add `tools/openapi/validate.sh` with a pinned independent validator, run it in `.github/workflows/ci.yml` (tag-only triggers unchanged), update `docs/public-email-api.md` and record evidence.

## Phase 7 — MVP acceptance and release gate

- [ ] T044 Run the full solution, Playwright and TLS/Postfix labs for the MVP: two senders with display names, text and HTML, Cc/Bcc/Reply-To, independent DKIM check, tenant isolation and no payload or addresses in logs; record evidence.

### External acceptance (MVP, needs real infrastructure)

- [ ] T045 From Azure through the production relay with published SPF, DKIM and DMARC records, send to at least two major mailbox providers from two senders; record authentication results, header rendering, Bcc privacy, relay limits and inbox or spam placement (001-SC-009). Repeat over direct-MX once feature 002 provides it, recording it with 002 T061.

### MVP release gate

- [ ] T046 Enable the MVP send contract only after T044 and T045 are recorded, CI is green and the product owner has reviewed the MVP proposed defaults.

## Phase 8 — Later: content store [US2]

### Tests first

- [x] T047 [US2] Add `tests/backend/Applications.Tests/ContentStoreContractTests.cs`: streaming round trip at 0 bytes (refused), 1 byte, chunk boundaries and 50 MiB with a non-seekable source; offset reads; maximum exceeded; duplicate key; idempotent delete; redacted errors. As `Mail/ContentStoreTests.cs`.
- [x] T048 [US2] Add `tests/backend/Applications.Tests/ContentEncryptionTests.cs`: no plaintext in stored bytes; tamper, truncation, reordering, cross-tenant substitution, unknown key ID and retired key reads. In `Mail/ContentStoreTests.cs`.
- [x] T049 [P] [US2] Add `S3ContentBackendTests.cs`, `AzureBlobContentBackendTests.cs` and `ContentStorageConfigurationTests.cs` in `tests/backend/Applications.Tests/`: multipart abort, conditional create, HTTPS only, explicit mode, Local refused in Production. S3 in `Mail/S3ContentBackendTests.cs`; Azure and configuration in `Mail/ContentStoreTests.cs`; both against real servers in `Mail/ContentBackendLabTests.cs`.

### Implementation

- [x] T050 [US2] Add `src/backend/Business/Mail/IContentStore.cs` (port, reference, redacted exceptions).
- [x] T051 [US2] Add `ContentEncryption.cs`, `IContentObjectBackend.cs`, `EncryptedContentStore.cs` and `LocalContentBackend.cs` in `src/backend/Infrastructures/Storage/`. The local backend is in `ContentBackends.cs`.
- [x] T052 [P] [US2] Add `S3ContentBackend.cs` and `AzureBlobContentBackend.cs` in `src/backend/Infrastructures/Storage/`. Azure is in `ContentBackends.cs`.
- [x] T053 [US2] Add `src/backend/Applications/Storage/ContentStorageConfiguration.cs` (disabled unless configured). As `ContentStorageConfiguration` in `Infrastructures/Storage/EncryptedContentStore.cs`.
- [x] T054 [US2] Add `tools/content/run-object-store-lab.sh` running the contract tests against a local S3-compatible server and Azurite; write `docs/content-storage.md` and record evidence. Against SeaweedFS and Azurite; not Amazon S3 or Azure (T110).

## Phase 9 — Later: attachment ADR and scanner [US2]

- [x] T005b Write the attachment ADR (next free number in `adr/`): upload contract, encryption, scanner policy, fingerprint v3, lifecycle, sizes and timing. As `adr/0282-attachments.md`, which lists the differences from this plan.
- [x] T055 [US2] Add failing `tests/backend/Applications.Tests/ClamdContentScannerTests.cs` against a fake clamd socket: framing, OK, FOUND, limits exceeded, size error, garbage, oversized reply, timeout, refused connection, cancellation. As `Mail/ClamdContentScannerTests.cs`.
- [x] T056 [US2] Add `src/backend/Business/Mail/IContentScanner.cs`, `src/backend/Infrastructures/Scanning/ClamdContentScanner.cs` and `src/backend/Applications/Email/EmailAttachmentsConfiguration.cs` (scanner and `EmailAttachments:Enabled` settings). The configuration is in `EmailAttachmentsConfiguration.cs`.
- [x] T057 [US2] Add `tools/content/run-clamav-lab.sh` with reviewed `clamd.conf` limits and an environment-gated EICAR, 50 MiB file and 72 MiB message tests in `ClamdContentScannerTests.cs` with `StreamMaxLength` and `MaxFileSize` at least 80M; write `docs/malware-scanning.md` and record evidence. The limits are those of `infra/azure/images/clamav.Dockerfile`; the signatures are the ones in the image (T111 for updates).

## Phase 10 — Later: tenant attachment policy [US4]

### Tests first

- [x] T058 [US4] Add `tests/backend/Domains.Tests/AttachmentPolicyTests.cs`: defaults, ceilings, per-file ≤ total, disable with zero. As `Mail/AttachmentPolicyTests.cs`.
- [x] T059 [US4] Add `tests/backend/Applications.Tests/AttachmentPolicyHttpTests.cs` (extract the shared PostgreSQL host fixture from `AdminHttpTests.cs` into `PostgresHostFixture.cs`): session, CSRF, forced password change, tenant isolation, version conflict, audit, restricted roles. As `Outbound/AttachmentPolicyHttpTests.cs`; the shared fixture is `PostgresHostFixture`, with `Outbound/AdminSessions.cs`.
- [x] T060 [P] [US4] Add `src/frontend/tests/attachment-policy.spec.ts` (load, edit, validation, conflict, `en`/`it`, unavailable scanner notice, nothing in browser storage) and extend `src/frontend/tests/navigation.spec.ts`.

### Implementation

- [x] T061 [US4] Add `src/backend/Domains/Mail/AttachmentPolicy.cs`, `src/backend/Business/Email/AttachmentPolicyService.cs` and `IAttachmentPolicyStore.cs`.
- [x] T062 [US4] Add the policy and audit migration (RLS), `src/backend/Infrastructures/Email/PostgresAttachmentPolicyStore.cs`, and update `TenantDatabase.cs` and `RuntimeDatabaseGuard.cs` lists.
- [x] T063 [US4] Add `src/backend/Applications/Email/AttachmentPolicyEndpoints.cs` and map it in `src/backend/Applications/Administration/AdminEndpoints.cs`.
- [x] T064 [US4] Add `src/frontend/AttachmentPolicyPanel.tsx` and update `api.ts`, `App.tsx`, `PortalNavigation.tsx` and `i18n.ts`.
- [x] T065 [US4] Write `docs/attachment-policy-administration.md`, update `docs/database-runtime.md` and `docs/frontend.md`; record evidence.

## Phase 11 — Later: staged upload API [US2]

### Tests first

- [x] T066 [US2] Add `tests/backend/Domains.Tests/AttachmentDescriptorTests.cs`: file name and media type rules, NFC, descriptor digest vectors. As `Mail/AttachmentDescriptorTests.cs`.
- [x] T067 [US2] Add `tests/backend/Applications.Tests/UploadHttpTests.cs`: authentication and authorization before body read, header validation, 411/413/415, length and digest mismatch, duplicate, conflict, concurrent upload, scan outcomes under both policies, scanner and store outage leaving nothing usable, quotas, request budget, GET/DELETE scoping, disabled capability, no payload or file name in logs (001-FR-003, 001-FR-008, 001-FR-010, 001-FR-017). As `Outbound/UploadHttpTests.cs`; the upload lane of the request budget in `PublicEmailRequestBudgetTests.cs`.
- [x] T068 [US2] Add `tests/backend/Applications.Tests/ContentRetentionTests.cs`: expired, rejected, deleted and abandoned uploads removed idempotently; crash between object write and row completion; delete failure retried; dedicated role only. As `Outbound/ContentRetentionTests.cs`.

### Implementation

- [x] T069 [US2] Add `src/backend/Domains/Mail/AttachmentDescriptor.cs`.
- [x] T070 [US2] Add `src/backend/Business/Email/UploadService.cs`, `IUploadStore.cs` and `ContentRetentionService.cs`. Retention is in `ContentRetention.cs`.
- [x] T071 [US2] Add the `email_uploads` migration and functions, `PostgresUploadStore.cs` and `PostgresContentRetentionStore.cs` in `src/backend/Infrastructures/Email/`, with exact-grant guards, and update `TenantDatabase.cs`/`RuntimeDatabaseGuard.cs`.
- [x] T072 [US2] Add `src/backend/Applications/Email/UploadEndpoints.cs` and `ContentRetentionHostedService.cs`; wire them in `EmailAttachmentsConfiguration.cs` and `src/backend/Applications/Program.cs`; extend `PublicEmailRequestBudget.cs` with a separate upload lane and new outcomes.
- [x] T073 [US2] Add the upload location in `deploy/nginx/nginx.conf` with `deploy/nginx/upload-proxy.conf`, extend `tools/containers/run-edge-smoke.sh`, and update `docs/public-email-api.md`, `docs/database-runtime.md` and the upload operations in `email-v1.json` (with `OpenApiContractTests.cs`); record evidence.

## Phase 12 — Later: large-message pipeline [US2]

No public route accepts attachments in this phase.

### Tests first

- [x] T074 [US2] Extend `MimeKitEmailComposerTests.cs`: `multipart/mixed` shapes, order, RFC 2231 names, exact bytes from a streamed source, MIME ceiling. As `Outbound/AttachmentMessageTests.cs`. The MIME ceiling is enforced by the spool and tested there: accepted input cannot reach it.
- [x] T075 [US2] Add `tests/backend/Applications.Tests/OutboundSpoolTests.cs`: private permissions, no plaintext on disk, seek, deletion on success/failure, startup purge, full disk. A spool that cannot be written is in `Mail/AttachmentDispatchTests.cs`: the message waits.
- [x] T076 [US2] Extend `DkimMimeSignerTests.cs` with a 50 MiB, 20-part message verified independently with dkimpy, and tampered attachment failure. As `Mail/LargeMessageDispatchTests.cs`, checked by `tools/dkim/verify-fixtures.py --attachments`.
- [x] T077 [US2] Extend `MailKitEmailTransportTests.cs`: allowed tree, altered or extra part refused, `SIZE` too small gives `RejectedTooLarge` with no content sent, size-based timeout. In `Outbound/AttachmentMessageTests.cs`; the time by size in `Mail/DeliveryServiceTests.cs`.
- [x] T078 [US2] Add `tests/backend/Applications.Tests/LargeMessageDispatchTests.cs`: 001-SC-006 memory bound and size-scaled budgets at 0 and maximum. As `Mail/LargeMessageDispatchTests.cs`; budgets in `Mail/DeliveryServiceTests.cs` and `Outbound/AttachmentSendTests.cs`.

### Implementation

- [x] T079 [US2] Change `OutboundEmail` to a re-openable MIME source and add `RejectedTooLarge` in `src/backend/Business/Email/EmailTransport.cs`; adapt existing callers and tests.
- [x] T080 [US2] Add `src/backend/Infrastructures/Email/OutboundSpool.cs`; stream in `MimeKitEmailComposer.cs`.
- [x] T081 [US2] Stream signing and raise the bound in `DkimMimeSigner.cs` and `CurrentDkimSigner.cs`.
- [x] T082 [US2] Stream validation and add the `SIZE` check in `MailKitEmailTransport.cs`.
- [x] T083 [US2] Apply size-scaled budgets and the new outcome in `src/backend/Business/Email/OutboxDispatchService.cs`; run all dispatch regressions and record evidence. The dispatch service is `Business/Mail/DeliveryService.cs`.

## Phase 13 — Later: send with attachments [US2]

### Tests first

- [x] T084 [US2] Extend `EmailSubmissionTests.cs`: v3 vectors with attachments; name, type, order and byte changes change the digest; upload ID alone does not. In `tests/backend/Domains.Tests/EmailSubmissionTests.cs`.
- [x] T085 [US2] Add `tests/backend/Applications.Tests/AttachmentSendTests.cs`: transactional enqueue, every `upload_unavailable` case indistinct, limits after policy change, `attachment_scan_required`, replay after expiry and after payload purge, concurrent retries, no partial rows on rejection, retained-bytes quota. As `Outbound/AttachmentSendTests.cs`.
- [x] T086 [US2] In the same file: restart between accept and dispatch preserves bytes; store outage retries; missing/tampered object fails; policy tightened after accept scans before handoff; unavailable scanner never hands off; begin refuses unscanned attachments in SQL. Missing or altered content waits and is tried again instead of failing (ADR 0282); also `Mail/AttachmentDispatchTests.cs`.
- [x] T087 [US2] Extend `ContentRetentionTests.cs`: referenced content survives expiry and DELETE until payload purge; rows removed after message deletion; enqueue/retention race.

### Implementation

- [x] T088 [US2] Resolve upload descriptors in `src/backend/Business/Email/EmailOutboxService.cs` and complete `EmailSubmission.cs`.
- [x] T089 [US2] Add the migration for `email_outbox_attachments`, `content_bytes`, extended enqueue/claim/begin/complete/retention, scaled leases and new failure codes; update `PostgresEmailOutboxStore.cs`, `PostgresOutboxWorkerStore.cs`, `PostgresOutboxStatusStore.cs` and guards.
- [x] T090 [US2] Hydrate attachments and scan-on-demand in `OutboxDispatchService.cs` and `src/backend/Applications/Email/OutboxDispatchHostedService.cs`. In `Business/Mail/DeliveryService.cs`.
- [x] T091 [US2] Accept `attachments`, map new error codes and status values in `src/backend/Applications/Email/PublicEmailEndpoints.cs` and update `email-v1.json` with its contract tests.
- [x] T092 [US2] Update `docs/public-email-api.md`, `docs/email-submission.md`, `docs/content-storage.md` and `docs/database-runtime.md`; record evidence.

## Phase 14 — Later: packaging and local acceptance

- [x] T093 Add scratch spool volume, optional scanner service and content storage settings to `deploy/compose.yml` and `deploy/Dockerfile` as needed; update `tools/containers/check-compose.sh`, `run-smoke.sh` and `docs/container-deployment.md`. The scanner is in `deploy/compose.scanner.yml`; `run-smoke.sh` covers the DSN collector and needed no change.
- [x] T094 Add the object store and clamd labs to `.github/workflows/ci.yml` (tag-only triggers unchanged).
- [x] T095 Run an end-to-end local acceptance (HTTPS upload, send, restart, TLS relay capture, independent DKIM check, retention) and record it in `specs/evidenze.md`. `src/frontend/e2e/attachments.spec.ts`.
- [x] T096 Update `docs/backup-recovery.md` with KEK, object and database backup/restore order and verify it with synthetic data. `src/frontend/e2e/restore.spec.ts`; a real restore drill is T113.
- [x] T097 Verify tenant isolation, denied access and absence of payload, names, addresses and secrets in logs and telemetry across all new paths.

### External acceptance (Later, needs real infrastructure; do not close from local labs)

- [ ] T110 Run the content store contract against real Azure Blob and AWS S3 (and the intended on-premises S3 server), with private network, identity and lifecycle rules.
- [ ] T111 Operate a real clamd with signature updates: unavailable, stale signatures, concurrency and 50 MiB latency.
- [ ] T112 Send maximum-size and Cc/Bcc messages through the production relay; record its size limit, timeouts and received DKIM result.
- [ ] T113 Restore drill: database, objects and keys; verify accepted messages and replay.
- [ ] T114 Load test concurrent uploads and large dispatch in the target deployment (memory, scratch space, edge timeouts).

### Attachment release gate

- [ ] T120 Product, privacy and operations review the proposed defaults in [spec.md](spec.md#proposed-defaults-review), including retention and backup lifecycle.
- [ ] T121 Enable attachment sending only after all required tests pass, T110–T114 and T120 are recorded, and operational storage/scanner configuration is verified.
