# Implementation Plan: IMAP, SMTP submission and mail authentication

**Branch**: `main` | **Feature Directory**: `specs/009-imap-submission-auth` | **Date**: 2026-12-24 | **Spec**: [spec.md](./spec.md)

## Summary

Not part of the MVP. Add mail authentication (app passwords, tenant OIDC, throttling), the `imap` role with an in-house IMAP server over the 008 store, the `submission` role over the 004 SMTP engine and 008 submission, client discovery, and interoperability evidence.

## Technical Context

**Language/Version**: .NET 11
**Primary Dependencies**: `System.IO.Pipelines`, `SslStream`, Npgsql, MimeKit; Proposed default (review): `Microsoft.IdentityModel.JsonWebTokens` and `Microsoft.IdentityModel.Protocols.OpenIdConnect` for token validation; MailKit in tests only as client
**Storage**: PostgreSQL (credentials, links, throttles, mailbox state), `IContentStore`
**Testing**: xUnit domain, session and PostgreSQL tests; imaptest; MailKit clients; Playwright
**Target Platform**: Linux containers
**Project Type**: `MailHost` roles plus web API endpoints
**Performance/Scale**: NEEDS CLARIFICATION (OQ-012)
**Constraints**: TLS only; deny by default; disabled by default; redaction

## Constitution Check

- [x] IMAP grammar and SASL parsing are pure in `Domains/Mail`; use cases in `Business/Mail`; sockets in `MailHost`.
- [x] TDD, fuzzing and independent clients planned.
- [x] Tenant derived from verified login domain and credential.
- [x] Secrets digested, never logged.
- [x] Submission preserves durable enqueue and uncertain handoff semantics.
- [x] ADR for authentication and IMAP capability policy is a task.

## Design and Research

### Authentication

`MailAuthenticationService` takes `(mechanism, address, secret|token, scope, source)` and returns a `MailIdentity(tenantId, principalId, credentialId, expiry)` or a generic failure. Order: throttle reserve → resolve address domain to tenant → verify app password digest or token → check principal, tenant and scope. Unknown accounts run a dummy digest comparison. Sessions revalidate the identity at most every 60 seconds and on change notification; token sessions end at token expiry (IMAP `BYE`, SMTP `421`).

App password format: `rym_` prefix plus random base32, at least 128 bits. A fast digest (SHA-256) is sufficient for high-entropy server-generated secrets, as for API keys (ADR 0033).

`PostgresMailAuth` is EXECUTE-only: lookup, record failure, record use. The `imap` role additionally uses `PostgresMailAccess`; `submission` uses `PostgresMailSubmit` (both defined by 008).

### IMAP server

```text
Domains/Mail/Imap      lexer (literals), command model, sequence set, FETCH/SEARCH grammar, modified UTF-7, response encoder
Business/Mail/Imap     selected-folder view (sequence ↔ UID), pending updates, command use cases over IMailboxStore
MailHost/Imap          session state machine, IDLE, limits, TLS
```

The sequence view holds only UIDs and flags needed to emit updates. `EXPUNGE` is withheld during `FETCH`, `STORE` and `SEARCH` by sequence number. One notification listener per process fans out to sessions; polling covers lost notifications. `ENVELOPE`, `BODYSTRUCTURE` and headers come from PostgreSQL; bodies are streamed, with ranged reads where `IContentStore` provides them.

Implementation order follows capability honesty: rev1 core → UIDPLUS/MOVE/SPECIAL-USE/NAMESPACE/IDLE/QUOTA → CONDSTORE → QRESYNC → remaining rev2 items and `IMAP4rev2`.

No mature .NET IMAP server library exists, so the server is our own (ADR 0252).

### Submission

`SmtpProfile.Submission` on the 004 engine adds `AUTH`, mandatory TLS and sender checks, then calls `IMailboxSubmission`. No second SMTP parser.

### Discovery

Static XML built from configuration and active mail domains, served by `Applications`; NGINX forwards only the exact discovery paths. Per-domain host certificates come from 006 and records from 005; `IDomainMailCapabilities` is extended for submission, IMAP and autodiscovery.

## Cross-feature phase order

See [004 plan](../004-inbound-smtp/plan.md#cross-feature-phase-order). P2 may start after 008-P1; P1 needs 008-P2; P3 needs 008-P3 and P1; P5 needs 008-P7 and 004-P2; 008-P6 waits for P1.

## Project Structure

```text
src/backend/Domains/Mail/{Imap,Sasl}/
src/backend/Business/Mail/{Authentication,Imap}/
src/backend/Infrastructures/Mail/
src/backend/Infrastructures/Administration/AdministrationMigration<next>.cs
src/backend/MailHost/{Imap,Submission}/
src/backend/Applications/Mail/{MailCredentialEndpoints.cs,MailIdentityProviderEndpoints.cs,MailDiscoveryEndpoints.cs}
src/frontend/{AppPasswordPanel.tsx,MailIdentityPanel.tsx}
tests/backend/Domains.Tests/Mail/
tests/backend/MailHost.Tests/{Imap,Submission}/
tests/backend/Applications.Tests/Mail/
tools/mail-lab/
```

**Structure Decision**: As above.

## Risks and Rollback

- Client quirks are the main compatibility risk: capabilities can be disabled individually by configuration.
- A sequence or UID error corrupts client caches: two-node randomized tests are gates; changing UIDVALIDITY is the recovery of last resort.
- Outbound token discovery is an SSRF surface: destination restrictions are tested.
- Mainstream clients may not offer OAuth for tenant issuers: app passwords remain the baseline.
- Rollback: disable `Imap:Enabled` / `Submission:Enabled`; no data migration is reversed.

## Complexity Tracking

| Exception | Reason | Simpler alternative rejected because |
|---|---|---|
| In-house IMAP server | ADR 0252 | Dovecot/Stalwart rejected by the product owner |
| Two SASL token mechanisms | Client reality | `XOAUTH2` is still common alongside `OAUTHBEARER` |
