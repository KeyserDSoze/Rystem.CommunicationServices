# Implementation Plan: Outbound HTML and attachments

**Branch**: `main` | **Feature Directory**: `specs/001-outbound-content` | **Date**: 2026-12-23 | **Spec**: [spec.md](./spec.md)

## Summary

Extend the public send contract, immutable domain submission, PostgreSQL outbox and MIME composition to support HTML and attachments while preserving authorization fencing, exact idempotency, bounded resource use and current text-only compatibility. The HTML-only increment is implemented under ADR 0251; do not implement attachment composition before durable storage and retention semantics are decided.

## Technical Context

**Language/Version**: .NET 11; SDK selected by `global.json`
**Primary Dependencies**: ASP.NET Core, MimeKit/MailKit, Npgsql, PostgreSQL
**Storage**: PostgreSQL outbox; possible object storage is unresolved
**Testing**: xUnit domain, application and infrastructure tests; isolated PostgreSQL/MIME acceptance as needed
**Target Platform**: Linux containers; Docker/on-premises and Azure baseline
**Project Type**: Modular-monolith backend with REST API and hosted worker
**Performance/Scale**: Existing 64 KiB request and 128 KiB MIME limits are current behavior, not approved attachment targets
**Constraints**: Tenant-scoped durable content; no payload logging; exact idempotency; secure scanning and lifecycle; no uncertain handoff retry

## Constitution Check

- [x] Domain boundaries are preserved.
- [x] TDD and integration coverage are planned.
- [x] Tenant isolation and denied-access behavior are required.
- [x] Payload privacy, scan gate and retention are explicit.
- [x] Durable acceptance and uncertain transport outcomes remain distinct.
- [x] Existing ADRs/docs and migration behavior are part of the change.

## Design and Research

### Existing architecture

The public endpoint parses bounded JSON and calls Business authorization/outbox services. `EmailSubmission` is immutable; text-only uses fingerprint v1 and HTML-bearing content uses v2. PostgreSQL schema 38 stores both alternatives in `email_outbox`; the worker rehydrates them and `MimeKitEmailComposer` generates bounded MIME. Payload purge and idempotency retention are enforced in database functions. The current immutable artifact port has integrity and conditional-create semantics but no email attachment lifecycle or scanner integration.

### Required design gates

Before staged attachment storage/API implementation, resolve `OQ-001` through `OQ-004` and `OQ-014` in [`questioni-aperte.md`](../questioni-aperte.md), and record an attachment-specific ADR covering:

1. Staged upload authorization, tenant/sender binding, expiry, retry/resume, cleanup and stable errors.
2. Configurable per-tenant/per-message file-count, file-size, total-size, request and MIME bounds.
3. Atomic database-to-object references, encrypted-content custody, tenant isolation and orphan cleanup.
4. Fingerprint versioning and exact retry behavior for all content and attachment semantics.
5. Tenant-configurable scanning values, scanner/provider integration, quarantine and unavailable behavior.
6. Logical and backup retention, deletion, restore and compatibility for existing rows/workers.

The exact limits and scanner policy remain open. No arbitrary values may be copied from current text or MIME caps and treated as approved attachment limits.

### Expected project paths

```text
src/backend/Domains/Email/EmailSubmission.cs
src/backend/Business/Email/EmailOutboxService.cs
src/backend/Business/Email/OutboxDispatchService.cs
src/backend/Infrastructures/Email/PostgresEmailOutboxStore.cs
src/backend/Infrastructures/Email/PostgresOutboxWorkerStore.cs
src/backend/Infrastructures/Email/MimeKitEmailComposer.cs
src/backend/Infrastructures/Administration/AdministrationMigration*.cs
src/backend/Applications/Email/PublicEmailEndpoints.cs
tests/backend/Domains.Tests/EmailSubmissionTests.cs
tests/backend/Applications.Tests/MimeKitEmailComposerTests.cs
tests/backend/Applications.Tests/AdminHttpTests.cs
```

Paths must be adjusted only after inspecting the actual migration/store contracts for the selected design.

## Risks and Rollback

- Schema and stored-function changes affect multiple restricted PostgreSQL roles and must be versioned and tested from empty and upgraded databases.
- Large or partially staged attachments can create orphaned objects; exact retry must not bind one key to different content.
- A changed fingerprint can affect old-message replay; preserve v1 handling for existing rows and define cross-version behavior.
- MIME or scanner size limits can disagree with ingress limits; enforce coherent byte accounting before enqueue and before transport.
- Storage/scanner failure must not result in partial acceptance or an unscanned handoff.
- Roll back by keeping the new API capability disabled until schema, worker, storage and acceptance checks are green; do not delete data or roll back migrations destructively.

## Complexity Tracking

| Exception | Reason | Simpler alternative rejected because |
|---|---|---|
| Durable attachment storage boundary | Required to make accepted messages restart-safe and retainable. | Keeping only in-memory bytes or storing only in final MIME would lose reliability or break existing pre-dispatch fencing. |
