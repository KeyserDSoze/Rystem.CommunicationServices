# Implementation Plan: Inbound SMTP (MX)

**Branch**: `main` | **Feature Directory**: `specs/004-inbound-smtp` | **Date**: 2026-12-24 | **Spec**: [spec.md](./spec.md)

## Summary

Add the `mx` role of `MailHost`: a bounded, strict SMTP server written in-house. **MVP** is its `FeedbackOnly` mode: receive DSN/ARF for direct-MX return paths and hand them to 002 `IFeedbackReportHandler`, with no mailboxes, object storage or scanner. Later, `Full` mode adds recipient validation through 008, SPF/DKIM/DMARC/ARC, abuse controls, ClamAV gate, durable acceptance and quarantine.

## Technical Context

**Language/Version**: .NET 11 (`global.json`), nullable, warnings as errors
**Primary Dependencies**: `System.Net.Sockets`, `System.IO.Pipelines`, `SslStream`, MimeKit (MIME, DKIM/ARC verification), DnsClient, Npgsql
**Storage**: PostgreSQL (state), `IContentStore` (content); no durable local queue
**Testing**: xUnit `Domains.Tests`, `Applications.Tests`, `tests/backend/MailHost.Tests` (from 002); Playwright for the quarantine panel; seeded fuzz and corpus tests
**Target Platform**: Linux containers; Azure mail VM first (007)
**Project Type**: Separate stateless host in the modular monolith
**Performance/Scale**: NEEDS CLARIFICATION (OQ-012). Engineering bound: 500 sessions per node, bounded memory per session
**Constraints**: Disabled by default; deny by default; no payload or address logging

## Constitution Check

- [x] Domain boundaries: grammar and policy in `Domains/Mail`, use cases and ports in `Business/Mail`, adapters in `Infrastructures/Mail`, sockets in `MailHost`.
- [x] TDD with unit, session and PostgreSQL integration coverage.
- [x] Tenant derived from the recipient directory, never from client claims; one tenant per transaction.
- [x] Encryption, retention and redaction defined; quarantine expiry.
- [x] Acceptance semantics explicit; duplicates after lost `250` documented.
- [x] ADR for the SMTP engine and Internet feedback trust is a task.

## Design and Research

### Modes and the handler seam

The session engine knows nothing about mailboxes. It calls an `IInboundMailHandler` (`Business/Mail/Inbound`): check a recipient and return a reply; consume the data of a transaction and return a reply. `FeedbackOnly` composes `FeedbackMailHandler` alone. `Full` composes the mailbox handler, which tries feedback addresses first. MVP code must not reference 001 or 008 types.

### Layers

```text
Domains/Mail/Smtp        command grammar, reply model, address rules, data decoder (CRLF state machine)
Domains/Mail/Auth        SPF, DMARC record/alignment, spam score, disposition
Business/Mail/Inbound    IInboundMailHandler, FeedbackMailHandler (MVP); InboundTransaction use case,
                         SpfEvaluator, InboundPolicy
Business/Mail            consumed (MVP): IFeedbackReportHandler (002), ICertificateSource (006)
                         later: IRecipientDirectory, mailbox store, IContentStore, IContentScanner, IDnsLookup
                         own later ports: ISenderAuthentication, IInboundAcceptanceStore, IGreylistStore,
                         IQuarantineStore
Infrastructures/Mail     PostgresMx role guard (MVP); PostgreSQL stores, DKIM/ARC, DNSBL
MailHost/Smtp            listener, session, limits, STARTTLS, PROXY v2, composition
```

The session engine is parameterized by a profile (MX or submission) so 009 reuses framing, `DATA` decoding, TLS upgrade and limits. Authentication commands exist only in the submission profile.

### Bounce-only flow (MVP)

`RCPT` → `AcceptsRecipientAsync(address)` → `DATA` into the bounded buffer (memory, then the encrypted ephemeral file) → `HandleAsync(recipientAddress, rawStream)` → reply from `Applied`, `Ignored`, `Rejected` or `Retry`. `FeedbackMailHandler` is only this mapping; it parses no address or report.

`MailHost` composes 002's `FeedbackReportService` and `PostgresReturnPathStore` under the `PostgresMx` identity, which gets EXECUTE on their functions only; this feature adds no migration for the MVP. The listener host name is `MailPlatform:MxHostName` (005), set to the same value as 002's bounce host (Proposed default (review)); its certificate comes from `FileCertificateSource` (006), delivered to the mail VM by 007. Each sending domain's return-path host has an MX to that name.

A token proves only that the reporter saw the envelope, not that the report is true; 002 limits its effect to the token's recipients.

### Parser

One `PipeReader` loop. Commands and data are read by a pure state machine that accepts only CRLF. After any bare CR/LF, NUL or early pipelining the session is terminal. No library SMTP server, no lenient mode.

### Acceptance transaction (`Full` mode)

`PostgresMx` receives EXECUTE on owner functions only: resolve recipient (wraps the 008 directory function), reserve greylist/rate, reserve content row, commit inbound (marks the content referenced and calls the 008 delivery function or quarantine insert). All functions `REVOKE ALL ... FROM PUBLIC`. Migration takes the next free number; `RuntimeDatabaseGuard` and `RestoredDatabaseVerification` object lists must be updated in the same commit.

The store validates the role at startup, following `PostgresOutboxWorkerStore.ValidateAsync`; the validated function set depends on `Mx:Mode`.

### DNS (`Full` mode)

Sender authentication uses 005's `IDnsLookup` (005-FR-038; 005 tasks T010 and T012, Phase 0b): `PTR`, bounded CNAME following, `Ok`/`NoData`/`NxDomain`/`Unavailable` and the `Authenticated` flag are already provided, so this feature neither extends it nor adds a port. `Unavailable` is a temporary error, never absence. The MVP listener performs no DNS lookup of its own.

### Rejected alternatives

- Accept-then-bounce: causes backscatter.
- Local durable spool: contradicts stateless nodes.
- Full PostgreSQL large objects: contradicts ADR 0252 storage decision.
- `SMTPUTF8`, `CHUNKING`, Sieve-style external forward: deferred.

## Cross-feature phase order

Shared by 004, 008 and 009. Each phase is committable green; listeners stay disabled until their release gate.

### MVP (no 008, 009, content store or scanner)

| Step | Phases | Prerequisites |
|---|---|---|
| M1 | 004-P1 grammar | none; can start immediately |
| M2 | 004-P2 session and host | 002 phase 6 (`MailHost`), 006 phase 3 (`FileCertificateSource`), 007 host contract |
| M3 | 004-P6 bounce intake and MVP gate | 002 phase 11 (T053–T054, `IFeedbackReportHandler`) |
| M4 | 002 end-to-end lab (002 T055), 007 packaging and direct-MX gate GM-B | M3 |

### After the MVP

| Step | Phases (parallel within a step) | Prerequisites |
|---|---|---|
| 1 | 008-P1 contracts, then 009-P2 IMAP grammar | 001 port types |
| 2 | 008-P2 schema/directory, 008-P3 store, 008-P4 admin and domain onboarding | 001 `IContentStore` |
| 3 | 004-P3 delivery, 004-P4 authentication, 004-P5 abuse/quarantine; 009-P1 authentication core | 001 scanner, 005 `IDnsLookup` (its Phase 0b) |
| 4 | 008-P5 search/rules, 008-P6 REST API, 009-P3 IMAP core, 009-P4 extensions | 009-P1 before 008-P6 |
| 5 | 008-P7 send-as, then 009-P5 submission; 008-P8 retention | 002 |
| 6 | 009-P6 autoconfiguration; gates 004-P7, 008-P9, 009-P7 | 006 certificates, 005 DNS |

Production `Full` mode requires at least one read path (008-P6 or 009-P3/P4) and 008-P8. **This gate does not apply to the bounce-only listener**, which needs no mailboxes, object storage or virus scanner (004-FR-042). Complaint parsing and verification is 002 phase 15; the listener does not change for it.

## Project Structure

```text
src/backend/Domains/Mail/Smtp/
src/backend/Domains/Mail/Auth/
src/backend/Business/Mail/
src/backend/Business/Mail/Inbound/
src/backend/Infrastructures/Mail/
src/backend/Infrastructures/Administration/AdministrationMigration<next>.cs
src/backend/MailHost/{Program.cs,Hosting/,Smtp/}
src/backend/Applications/Mail/QuarantineEndpoints.cs
src/frontend/QuarantinePanel.tsx
tests/backend/Domains.Tests/Mail/
tests/backend/MailHost.Tests/Smtp/
tests/backend/Applications.Tests/Mail/
deploy/Dockerfile   (existing `mailhost` stage from 002/007)
deploy/compose.stack.yml   (owned by 007)
```

**Structure Decision**: As above. `MailHost` and `MailHost.Tests` are created by 002; this feature adds the role. `MailHost` must not reference the web host project `Applications`; database source composition shared by both moves to `Infrastructures` (skip if 002 has done it).

## Risks and Rollback

- A public parser is the main security risk, already in the MVP: fuzzing, corpus and independent review are gates for `FeedbackOnly` too.
- Missing bounces (oversized, non-standard) leave bad addresses unsuppressed; counters make this visible.
- Wrong refusals lose mail permanently for senders: prefer `4xx` when the cause is ours.
- Changing MX records moves real mail; onboarding warns and requires confirmation (008).
- Rollback: set `Mx:Enabled=false`; external senders queue and retry. For `FeedbackOnly`, direct-MX then fails its preflight check 5. Restore previous MX for long outages. Schema changes are additive; no destructive down-migration.

## Complexity Tracking

| Exception | Reason | Simpler alternative rejected because |
|---|---|---|
| In-house SMTP server | ADR 0252 product decision | Postfix excluded by the product owner |
