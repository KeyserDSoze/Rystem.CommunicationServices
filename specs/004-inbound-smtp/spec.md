# Feature Specification: Inbound SMTP (MX)

**Feature Directory**: `specs/004-inbound-smtp`
**Created**: 2026-12-24
**Status**: Draft
**Input**: ADR 0250 and ADR 0252: in-house .NET MX server, object storage for content, PostgreSQL for state, ClamAV with tenant policy `off|required`; product-owner MVP priority (admin portal, sending API with templates, relay and direct-MX, on Azure; no mailboxes or IMAP)

"Proposed default (review)" marks a value chosen so that work is not blocked. It is normative until the product owner changes it.

## MVP scope

| Part | Scope | Needs |
|---|---|---|
| **MVP: bounce-only listener** (US-004-04, phases 1, 2, 6) | Receive DSN and ARF for direct-MX return paths and hand them to 002 `IFeedbackReportHandler` | 002, 006 file certificate source, 007 host contract. **No** 008, `IContentStore`, `IContentScanner`, object storage or IMAP |
| Later: full MX (US-004-01–03, phases 3–5, 7) | Mailbox delivery, sender authentication, abuse controls, quarantine | 001, 005, 008 |

Phase labels are stable identifiers referenced by 002 and 007; the MVP phases are 1, 2 and 6 and are executed first.

## User Scenarios & Testing

### User Story 4 — Receive bounces for direct delivery (Priority: P1, MVP) [US-004-04]

As a sending application, I want bounces that return after direct delivery to update recipient state and suppression, without the platform offering mailboxes.

**Why this priority**: Direct-MX is in the MVP and cannot be enabled without bounce reception (002-FR-047, 007-FR-017).
**Independent Test**: Start the `mx` role in `FeedbackOnly` mode with PostgreSQL and a certificate, with no object store, scanner or mailbox features; send messages to accepted and refused recipients with a fake `IFeedbackReportHandler`, then end to end with 002's implementation; verify handler calls, SMTP replies and that nothing is stored.

**Acceptance Scenarios**

1. **004-AC-14** **Given** `FeedbackOnly` mode, **when** a recipient is offered that `AcceptsRecipientAsync` does not accept, **then** it is refused and nothing is stored or relayed.
2. **004-AC-12** **Given** an accepted recipient, **when** `DATA` completes, **then** `HandleAsync` receives the recipient address and the unmodified message, and `250` is returned only after `Applied` or `Ignored`.
3. **004-AC-13** **Given** the handler returns `Retry` or is unavailable, **when** replying, **then** the MX answers `451` so the sender retries.
4. **004-AC-15** **Given** a permanent `5.1.1` DSN to a valid return-path address, **when** received end to end, **then** 002 marks the recipient `bounced` and suppresses it.
5. **004-AC-16** **Given** a complaint report, **when** it is received, **then** the listener suppresses nothing itself; only 002 may, and only for a DKIM-verified report from an allow-listed provider (002-FR-033).

### User Story 1 — Receive mail for a hosted address (Priority: P1) [US-004-01]

As a mailbox user of a tenant, I want mail sent by external systems to my address to arrive in my mailbox, and to be refused clearly when it cannot.

**Why this priority**: It is the entry point for every mailbox capability.
**Independent Test**: Start the `mx` role on loopback with a synthetic tenant, domain and mailbox; send with MailKit `SmtpClient`; verify the stored bytes, trace headers and mailbox entry; verify every refusal stores nothing.

**Acceptance Scenarios**

1. **004-AC-01** **Given** an active inbound domain and mailbox, **when** an external client completes a transaction, **then** `250` is sent only after content is durably stored and the database transaction committed, and the message is in the target folder.
2. **004-AC-02** **Given** an unknown recipient in a hosted domain or a recipient in a foreign domain, **when** `RCPT TO` is sent, **then** it is refused (`550 5.1.1` or `550 5.7.1`) and nothing is stored or relayed.
3. **004-AC-03** **Given** storage, database, or a required scanner is unavailable, **when** `DATA` completes, **then** the reply is `451` and no mailbox entry exists.
4. **004-AC-04** **Given** an alias or catch-all, **when** mail is accepted, **then** every resolved mailbox receives one entry atomically and no external address is contacted.

### User Story 2 — Resist hostile SMTP input (Priority: P1) [US-004-02]

As a platform operator, I want the public listener to reject malformed, smuggled, oversized and abusive traffic within fixed resource bounds.

**Why this priority**: Port 25 is exposed to the Internet and the parser is our own code.
**Independent Test**: Replay a malformed corpus, smuggling vectors, slow-client and flood scenarios against the session engine and assert replies, connection closure, memory bounds and absence of stored data.

**Acceptance Scenarios**

1. **004-AC-05** **Given** a bare LF or bare CR in a command or in message data, **when** it is received, **then** the transaction is refused, the connection closed and no message or second message is produced.
2. **004-AC-06** **Given** bytes pipelined after `STARTTLS`, before the `354` reply or before the greeting, **when** detected, **then** the connection is closed and the bytes are never interpreted.
3. **004-AC-07** **Given** limits on line length, size, recipients, errors, time or connections are exceeded, **when** this occurs, **then** the documented reply is sent and resources are released.

### User Story 3 — Judge authenticity and abuse (Priority: P1) [US-004-03]

As a tenant administrator, I want SPF, DKIM, DMARC and ARC evaluated, malware refused and suspicious mail sent to Junk or quarantine, so users are protected.

**Why this priority**: A mailbox service without these controls is not safe to expose.
**Independent Test**: With a synthetic DNS zone and test keys, send passing, failing, aligned, unaligned, forwarded and infected messages; assert the disposition and the `Authentication-Results` header.

**Acceptance Scenarios**

1. **004-AC-08** **Given** a sender domain with `p=reject` and no aligned pass, **when** the message arrives without a trusted ARC chain, **then** it is refused `550 5.7.1`.
2. **004-AC-09** **Given** `p=quarantine` or a spam score at or above the Junk threshold, **when** accepted, **then** it is delivered to Junk.
3. **004-AC-10** **Given** an infected message under scan policy `required`, **when** `DATA` completes, **then** it is refused permanently and no content is retained.
4. **004-AC-11** **Given** a quarantined message, **when** the tenant administrator releases or deletes it, **then** the action is tenant-scoped, audited and never exposes the body in the admin UI.

### Edge Cases

- `MAIL FROM:<>`, `postmaster`, source routes, address literals, `%` and `!` local parts, quoted local parts, IDN domains, non-ASCII envelope addresses, plus-addressing and mixed-case local parts.
- Recipients of two tenants in one transaction; duplicate recipients resolving to one mailbox; alias cycles; mailbox deleted, over quota or disabled between `RCPT` and end of `DATA`.
- Client disconnect during `DATA`, after commit but before `250` (the sender retries and a duplicate is possible), node restart mid-session.
- Multiple or missing `From`, forged `Authentication-Results`, excessive `Received` count, huge header block, thousands of MIME parts, deeply nested MIME, many DKIM signatures.
- DNS timeout, SERVFAIL, CNAME chains, SPF lookup limits, DNSBL error codes, scanner limit smaller than message size.
- Tenant suspended, domain disabled, released or with an expired ownership proof.

## Requirements

### Functional Requirements — protocol

- **004-FR-001**: The MX listener MUST be a role (`MailHost:Role=mx`) of `src/backend/MailHost`, disabled by default (`Mx:Enabled=false`), with an explicit `Mx:Mode` = `FeedbackOnly` | `Full` (no default), and MUST refuse to start when a dependency or safety setting required by that mode is missing. `Full` is refused until its phases are released.
- **004-FR-002**: The server MUST implement RFC 5321 `EHLO`, `HELO`, `MAIL`, `RCPT`, `DATA`, `RSET`, `NOOP`, `QUIT`, `VRFY` (always `252`), `HELP`; `EXPN` and `AUTH` are refused `502`. AUTH is never advertised on the MX.
- **004-FR-003**: The server MUST advertise `SIZE`, `PIPELINING`, `8BITMIME`, `ENHANCEDSTATUSCODES` and, when a certificate is available, `STARTTLS`.
- **004-FR-004**: Proposed default (review): `SMTPUTF8` is not advertised; non-ASCII envelope addresses are refused `553 5.6.7`; IDN domains are accepted only as A-labels.
- **004-FR-005**: Proposed default (review): `CHUNKING`/`BDAT`, `DSN`, `REQUIRETLS` are not advertised. `BDAT` MUST be answered `502` and the connection closed, so chunk bytes are never read as commands.
- **004-FR-006**: `STARTTLS` MUST use the 006 `ICertificateSource` (`CertificateUsage.Mx`) selected by SNI, TLS 1.2 or later, reset all session state, and close the connection if any plaintext byte followed the command. TLS is opportunistic on port 25. A client that sends no SNI gets the default host certificate of 006.
- **004-FR-007**: Only `CR LF . CR LF` MUST end message data; dot-unstuffing follows RFC 5321. Bare CR, bare LF and NUL MUST cause refusal and connection closure. Bytes are never "repaired".
- **004-FR-008**: Proposed default (review) limits: command line 1024 octets; text line 998 octets plus CRLF; header block 256 KiB; 500 header fields; MIME depth 20 and 1,000 parts for analysis; 100 recipients and 100 transactions per session; 10 protocol errors; command timeout 300 s, data block timeout 180 s, session lifetime 30 min.
- **004-FR-009**: Proposed default (review): platform message ceiling 75,497,472 bytes (72 MiB, `Mx:MaximumMessageBytes`, equal to the composed MIME ceiling of 001), tenants may lower it. `SIZE` is enforced on the declared value at `MAIL`/`RCPT` and on actual bytes during `DATA`. These values apply to `Full` mode; `FeedbackOnly` has its own bounds (004-FR-038).

### Functional Requirements — recipients and relay

- **004-FR-010**: Every recipient MUST be validated at `RCPT TO`: through `IFeedbackReportHandler` (004-FR-030) and, in `Full` mode, otherwise through `IRecipientDirectory` (008). The server MUST NOT relay: from any source address, the only recipients accepted are those in an active inbound domain or accepted by `IFeedbackReportHandler`.
- **004-FR-011**: In `Full` mode `postmaster@` every active inbound domain and `<Postmaster>` without domain MUST be accepted; `MAIL FROM:<>` MUST be accepted in every mode. Source routes and address literals are refused.
- **004-FR-012**: Proposed default (review): one tenant per transaction; a recipient of another tenant gets `452 4.5.3` so the sender retries separately.
- **004-FR-013**: Over-quota mailboxes get `452 4.2.2`; disabled or deleted mailboxes `550 5.2.1`; suspended tenant or expired ownership-proof grace `451 4.3.0`. Once accepted, quota may be exceeded by that message; no post-acceptance bounce is produced.
- **004-FR-014**: The MX MUST NOT generate DSNs, auto-replies or forwards to external systems. All refusals happen in the SMTP session.

### Functional Requirements — authenticity, policy and abuse

- **004-FR-015**: The server MUST evaluate SPF (RFC 7208, including 10 DNS-term and 2 void-lookup limits), DKIM (MimeKit verification, at most 5 signatures), DMARC (RFC 7489, organizational domain from the pinned PSL) and ARC (MimeKit).
- **004-FR-016**: A message MUST have exactly one `From` header containing one address; otherwise it is refused `554 5.6.0` (Proposed default (review)).
- **004-FR-017**: Proposed default (review): DMARC `reject` refuses in session, `quarantine` delivers to Junk; a tenant may downgrade `reject` to Junk. A passing ARC chain from a tenant-trusted sealer (default: none) may override. SPF fail or DKIM fail alone only affects the score. A DNS temporary error that prevents a reject decision yields `451`. Aggregate report sending is not included.
- **004-FR-018**: The server MUST strip `Authentication-Results` headers that carry its own authserv-id and prepend its own `Authentication-Results`, `Received` and `Return-Path`.
- **004-FR-019**: DNSBL zones are operator-configured, default none. A listing refuses recipients other than postmaster/abuse with `550 5.7.1`; lookup failure or zone error codes are ignored.
- **004-FR-020**: Greylisting is per tenant, Proposed default (review) off; when on: `451 4.7.1`, minimum delay 5 min, retry window 24 h, client network (/24, /64) remembered 30 days, state shared in PostgreSQL.
- **004-FR-021**: Connection, per-source-network and per-tenant acceptance rates MUST be bounded (`421 4.7.0` / `451 4.7.1`). Proposed default (review): 500 connections per node, 10 concurrent and 60 new per minute per source address per node; 5 unknown recipients then delayed replies, 10 then disconnect.
- **004-FR-022**: PROXY protocol v2 MUST follow the 007 host contract: `MailHost:ProxyProtocol:Mode` = `Off` | `Required`, honoured only from `TrustedPeers`; when off the TCP peer is the client address.
- **004-FR-023**: Spam scoring MUST be a deterministic, explainable rule sum over authentication results, DNSBL, EHLO/PTR anomalies, attachment types and tenant allow/block lists. Proposed default (review): Junk at 5.0, quarantine at 10.0, refuse at 15.0. No statistical learning in this feature.
- **004-FR-024**: The tenant scan policy (value owned by 001) applies to the **whole** inbound message, not only attachments; 001's "attachments only" scope covers only its own outbound submissions. Under `required`, `IContentScanner` MUST run before acceptance: `Unavailable` → `451 4.7.1`; `Infected` (including exceeded scanner limits) → `550 5.7.1` with nothing retained. Deployed clamd `StreamMaxLength` and `MaxFileSize` MUST be at least 80M (as in 001), `MaxScanSize` at least 200M, with `AlertExceedsMax yes`, otherwise `Full` mode readiness fails. The policy MUST be readable by the `mx` capability.
- **004-FR-025**: Quarantine MUST be tenant-scoped, encrypted, excluded from user folders and search, expire after 30 days (Proposed default (review)) and support audited release and delete by the tenant administrator.

### Functional Requirements — acceptance and delivery (`Full` mode)

- **004-FR-026**: Order MUST be: receive → parse → authenticate → scan → score → reserve a content row → store through `IContentStore` → one PostgreSQL transaction (content reference, mailbox entries or quarantine record) → `250`. Any failure yields a `4xx`. Following 001, the row exists before the object, so abandoned objects are collected without listing the store.
- **004-FR-027**: Buffering MUST be bounded: memory up to 1 MiB, then an ephemeral file encrypted with a per-process key and deleted with the transaction. It is not a queue.
- **004-FR-028**: Loop protection MUST refuse more than 100 `Received` headers or an existing `Delivered-To` equal to the recipient with `554 5.4.6`.
- **004-FR-029**: Local delivery MUST use the 008 mailbox store, which applies mailbox rules and quota accounting.

### Functional Requirements — delivery feedback (MVP)

002 owns `IFeedbackReportHandler`: recipient recognition, report parsing, correlation, trust, suppression and events. The listener decides none of these.

- **004-FR-030**: At `RCPT`, the listener MUST ask `IFeedbackReportHandler.AcceptsRecipientAsync(address)`, passing the address as received. It recognizes the return-path addresses `b+<token>@<label>.<domain>` of every sending domain (one return-path host per domain, default `bounce.<domain>`, not a single platform domain) and the feedback address `fbl@<bounce host>` (002-FR-052). Accepted → `250`; not accepted → `550 5.1.1`; failure or unavailable → `451`. In `Full` mode this is asked before the recipient directory. Such mail never reaches a mailbox.
- **004-FR-031**: Complaint reports are passed to the handler like any other message, and the listener MUST pass the bytes unmodified so that DKIM can be verified. Only the handler may suppress, and for complaints only when the report is DKIM-verified from an allow-listed feedback provider and addressed to the platform (002-FR-033, 002-FR-052; Proposed default (review): the list is empty).
- **004-FR-032**: The existing private DSN channel (ADR 0065) and `TrustedDsnApplication` MUST remain unchanged.
- **004-FR-036**: After `DATA`, the listener MUST call `HandleAsync(recipientAddress, rawStream)` and reply: `Applied` or `Ignored` → `250`; `Retry` or failure → `451`; `Rejected` → `550 5.7.1` (Proposed default (review)).
- **004-FR-038**: `FeedbackOnly` mode MUST NOT use object storage, `IContentStore`, `IContentScanner`, the recipient directory or mailbox store, and persists no report bytes beyond the bounded buffer of 004-FR-027; it is exempt from the scan policy because nothing is retained or delivered. Proposed default (review): one recipient per transaction, `SIZE` 10 MiB.
- **004-FR-039**: In `FeedbackOnly` mode `postmaster` and `abuse` at return-path hosts, unless the handler accepts them, are refused (Proposed default (review), a documented deviation from RFC 5321) because no mailbox exists.
- **004-FR-040**: The preflight probe of 002-FR-047 check 5 is answered through `AcceptsRecipientAsync`; the listener needs no special case.
- **004-FR-041**: `FeedbackOnly` MUST implement the protocol, TLS, limit, redaction and host requirements of this specification (004-FR-002–009 with the bounds of 004-FR-038, 021, 022, 027 and 033–035). Authentication, DNSBL, greylisting and spam scoring are not applied.
- **004-FR-042**: The bounce-only listener is **exempt from the production gate of `Full` mode**. It MUST NOT require mailboxes or any read path (008, 009), retention (008-P8), inbound domain onboarding, object storage, `IContentStore`, ClamAV or `IContentScanner`. Its production enablement on Azure, also when the `delivery` role runs outside Azure, requires only: phases 1, 2 and 6 green with the security review, operator certificate files (006-US-02) with STARTTLS verified, the return-path MX records and the MVP external acceptance (007 GM-B). Proposed default (review): in production it is not ready without a certificate.

### Functional Requirements — security and operations

- **004-FR-033**: The `mx` role MUST use its own restricted database capability (`PostgresMx`), EXECUTE-only, without table grants. In `FeedbackOnly` mode it may execute only the restricted functions behind 002's handler.
- **004-FR-034**: Logs and telemetry MUST NOT contain addresses, subjects, headers, content, tokens or raw peer text. Only bounded counters, reply classes and random session IDs are emitted.
- **004-FR-035**: The role MUST meet the 007 host contract: container port 2525 (published as 25), private health port 8081 (`/health/live`, `/health/ready`) and bounded drain on shutdown.

### Key Entities

- **SMTP session / transaction**: In-memory, bounded; never persisted as a queue.
- **Inbound message**: Content reference, envelope, authentication results, disposition; owned by one tenant.
- **Quarantine record**: Tenant, content reference, recipients, reason codes, expiry, release state.
- **Inbound policy**: Per-tenant size, scan (policy value owned by 001), greylisting, DMARC handling, thresholds, allow/block lists, trusted ARC sealers.

## Success Criteria

- **004-SC-000** (MVP): A real remote DSN for a direct delivery updates the recipient to `bounced` and, for `5.1.1`, suppresses it, on a deployment without object storage, scanner or mailbox features.
- **004-SC-001**: Accepted mail is never lost after `250` in restart and fault-injection tests.
- **004-SC-002**: The smuggling, open-relay and malformed-input suites have zero accepted unintended messages.
- **004-SC-003**: A node with 500 concurrent hostile sessions stays within a documented memory bound and recovers without restart.
- **004-SC-004**: SPF, DKIM, DMARC and ARC results match published test vectors and an independent implementation on the lab corpus.
- **004-SC-005**: Independent senders (MailKit, Postfix peer, at least two large public providers in external acceptance) deliver with and without TLS.

## Assumptions and Boundaries

- MVP depends only on: the `MailHost` project and `IFeedbackReportHandler` (002); `ICertificateSource` with operator files (006); host contract and packaging (007).
- `Full` mode also depends on: `IContentStore`, `IContentScanner` and tenant scan policy (001); `IDnsLookup` (005); `IRecipientDirectory` and mailbox store (008).
- Inbound and mailbox events are not in the 003 catalog; this feature emits none (Proposed default (review)).
- Mailbox MX records and inbound domain activation are owned by 008, return-path records by 002; DNS writes by 005.
- Out of scope: outbound forwarding, SRS/ARC sealing, auto-replies, DMARC aggregate reporting, MTA-STS/DANE/TLS-RPT, statistical spam filtering, port 587/465 (009).
- Passing local tests does not establish deliverability or production readiness.

## Existing Behavior and Gap

- There is no SMTP listener. `src/backend/Infrastructures/Email/MailKitEmailTransport.cs` is client-side only.
- `src/backend/Infrastructures/Email/DnsDomainResolver.cs` (`IDomainDns`) reads TXT only. SPF, DKIM and DMARC use the shared `IDnsLookup` port of 005 (005-FR-038); this feature defines no DNS port.
- `DkimMimeSigner` signs outbound mail; no verification exists. `PublicationDiagnostics.cs` checks record publication, not authentication.
- `DsnMimeExtractor`/`DeliveryStatusReportParser` accept a strict ASCII subset for a trusted private channel (`docs/delivery-status-notifications.md`). 002 reuses them behind its handler; Internet DSNs vary more, so its tests need provider-shaped samples.
- `DomainAdmissionPolicy` and the pinned PSL (`src/backend/Domains/Email/PublicSuffix/`) exist and are reused.
- Domain proof freshness is 24 hours (`docs/email-domains.md`); inbound needs a longer, separately recorded grace (008-FR-010).

## Verification

MVP: 004-AC-05–07 and 12–16. `Domains.Tests/Mail` (grammar, decoding, policy, scoring), `MailHost.Tests` (session behavior over loopback), `Applications.Tests/Mail` (PostgreSQL roles, storage, events), `src/frontend/tests/quarantine.spec.ts`, and external acceptance. See [plan.md](plan.md), [tasks.md](tasks.md), ADR 0250 and ADR 0252.
