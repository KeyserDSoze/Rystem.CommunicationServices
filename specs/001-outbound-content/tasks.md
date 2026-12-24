# Tasks: Outbound HTML and attachments

[Specification](spec.md) · [Plan](plan.md)

Attachment tasks remain open until required decisions are resolved. HTML implementation and green regression evidence are recorded, but the endpoint/MIME tests did not execute to an expected red result before implementation because the initial build stopped on nullable compiler errors; this TDD evidence gap is not claimed as a complete Red → Green cycle.

## Phase 1 — Decisions and baseline

- [x] T001 Record actual baseline results for `Domains.Tests` and `Applications.Tests` in `specs/evidenze.md`; verified 2026-12-23 with `dotnet test Rystem.CommunicationServices.slnx -c Release --no-restore` (537 passed, 2 skipped) using .NET SDK 11.0.101 and ephemeral PostgreSQL 17 Alpine. This is a baseline, not a Red phase.
- [ ] T002 Resolve OQ-001: define staged-upload authorization, tenant/sender binding, expiry, retry and cleanup.
- [ ] T003 Resolve OQ-002: approve tenant/message-specific attachment count, per-file, total-size and MIME bounds.
- [ ] T004 Resolve OQ-003/OQ-004/OQ-014: approve content storage, encryption, scan provider/policy, retention, deletion, backup and restore.
- [x] T005a Record the HTML-only contract, schema 38 and v1/v2 fingerprint compatibility in [ADR 0251](../../adr/0251-outbound-html-content-and-fingerprint.md).
- [ ] T005b Write the separate attachment storage, scanning, fingerprint and lifecycle ADR after OQ-001–004 and OQ-014 are resolved.

## Phase 2 — User Story 1: rich content (Priority P1)

### Tests first

- [x] T006 [US1] Add domain tests in `tests/backend/Domains.Tests/EmailSubmissionTests.cs` for plain, HTML and combined content, normalization, strict Unicode, limits, immutability and redacted serialization. The new API initially failed to compile because the HTML overload/property did not exist.
- [ ] T007 [US1] Endpoint coverage for HTML-only and changed-HTML idempotency is green in `AdminHttpTests`; record an observed endpoint-specific red run before closing the strict TDD gate.
- [ ] T008 [US1] MIME tests independently parse text/HTML alternatives and HTML-only content and now pass; record an observed MIME-specific red run before closing the strict TDD gate.

### Implementation

- [x] T009 [US1] Implement the versioned domain content and fingerprint contract in `src/backend/Domains/Email/EmailSubmission.cs`, retaining existing text-only behavior and v1 replay compatibility.
- [x] T010 [US1] Implement strict request parsing and stable error mapping in `src/backend/Applications/Email/PublicEmailEndpoints.cs`.
- [x] T011 [US1] Implement standards-compliant MIME alternatives in `src/backend/Infrastructures/Email/MimeKitEmailComposer.cs`, preserving envelope and DKIM invariants.
- [x] T012 [US1] Run domain/API/MIME and full solution regression tests, refactor and record command, environment and result in `specs/evidenze.md`.

## Phase 3 — User Story 2: safe durable attachments (Priority P1)

### Tests first

- [ ] T013 [US2] Add failing tests for content fingerprint changes across attachment bytes, names, media types and order.
- [ ] T014 [US2] Add failing persistence/integration tests for transactional enqueue, exact retry, conflict, tenant scope and worker restart.
- [ ] T015 [US2] Add failing storage/scanner tests for malformed, oversized, malware-positive, timeout, outage and partial-object cleanup.
- [ ] T016 [US2] Add failing retention/restore tests proving database and object lifecycle consistency and no dispatch after failed scan.

### Implementation

- [ ] T017 [US2] Implement the selected tenant-scoped attachment storage/scan ports in Business and Infrastructures; do not put provider code in Domains.
- [ ] T018 [US2] Add versioned PostgreSQL migrations/functions and restricted-role grants for attachment references, atomic fingerprint comparison and cleanup.
- [ ] T019 [US2] Integrate application admission with storage and scanning so acceptance is durable and scan policy cannot be bypassed.
- [ ] T020 [US2] Extend worker hydration and MIME composition to exact persisted attachment bytes and approved limits.
- [ ] T021 [US2] Verify isolated PostgreSQL, storage, scanner and transport acceptance including restart and ambiguous handoff; record evidence.
- [ ] T022 [US2] Update `docs/public-email-api.md`, `docs/email-submission.md`, retention/storage docs and relevant ADR links.

## Release gate

- [ ] T023 Enable attachment sending only after all required tests pass and approved operational storage/scanner configuration is verified; record deployment evidence before closing.
