# Feature Specification: Tenant-selected delivery (relay and direct-MX)

**Feature Directory**: `specs/002-tenant-delivery`
**Created**: 2026-12-24
**Status**: Draft
**Input**: User-approved scope (per-tenant relay or direct-MX), product-owner MVP priority (admin portal, REST sending from several sender addresses, secure mail that recipients accept as legitimate; relay **and** direct-MX; Azure), [ADR 0250](../../adr/0250-expanded-email-platform-scope.md), [ADR 0252](../../adr/0252-in-house-mail-servers-and-platform-decisions.md) and repository evidence

Values marked **Proposed default (review)** are sensible defaults chosen so work is not blocked. The product owner can change them without changing the structure of this specification.

## Release scope

| Story | MVP | Later |
|---|---|---|
| 002-US-01 Select and configure transports | All | — |
| 002-US-05 Be a legitimate sender | All | — |
| 002-US-06 See messages and send a test from the portal | All | — |
| 002-US-02 Direct-MX delivery | MX resolution, retries, per-recipient outcomes, no silent duplicates, opportunistic TLS | MTA-STS (002-AC-11, 002-FR-023), DANE (002-FR-024) |
| 002-US-03 Sending identity and reputation | Shared pool, preflight, EHLO/PTR, limits, warm-up, manual pause, external delivery host | Dedicated pools, automatic pause |
| 002-US-04 Asynchronous feedback | Bounces (DSN) received on the return path | Complaints (ARF) and feedback loops |

Requirements not named in the "Later" column are MVP.

## User Scenarios & Testing

### User Story 1 — Select and configure the tenant transport (Priority: P1, MVP) [002-US-01]

As a platform or tenant administrator, I want to configure relays in the portal and choose how a tenant's messages leave the service (platform relay, tenant relay or direct-MX) so that delivery uses the path and credentials I control.

**Why this priority**: Every later delivery behavior depends on an explicit, authorized and safely stored selection.
**Independent Test**: Through the admin API and portal, configure each mode for two tenants, submit a synthetic message for each, and verify the selected path is used, credentials are never returned, and a denied or missing selection stops the message without using another path.

**Acceptance Scenarios**

1. **[002-AC-01] Given** a tenant allowed to use its own relay, **when** the administrator saves host, port, TLS mode, username and password, **then** the password is stored encrypted, never returned, and new messages use that relay.
2. **[002-AC-02] Given** a tenant with no transport selected, **when** an application submits a message, **then** the request is refused with `transport_not_configured` and nothing is enqueued.
3. **[002-AC-03] Given** a message accepted for one transport, **when** that transport is unreachable, disabled or no longer allowed, **then** the message is retried or fails on that transport only and no other transport is tried.
4. **[002-AC-04] Given** a tenant not allowed to use direct-MX, **when** the administrator selects it, **then** the request is denied.
5. **[002-AC-05] Given** a tenant relay host that resolves to a non-public address, **when** it is saved or used, **then** it is refused and no connection is opened.
6. **[002-AC-19] Given** a platform administrator, **when** the platform relay is saved and tested in the portal, **then** platform-relay messages use it without a redeployment.

### User Story 2 — Deliver directly to recipient MX hosts without silent duplicates (Priority: P1, MVP) [002-US-02]

As a tenant application, I want the service to deliver my message to each recipient's mail server, retry temporary failures and tell me the outcome per recipient.

**Why this priority**: Direct-MX is part of the MVP and carries the duplicate, deliverability and abuse risks.
**Independent Test**: Against a scripted SMTP peer and lab DNS, exercise MX selection, TLS, 2xx/4xx/5xx replies and disconnects at every protocol phase; verify per-recipient state, retry timing and that an ambiguous outcome is never retried.

**Acceptance Scenarios**

1. **[002-AC-06] Given** a recipient domain with several MX records, **when** the preferred host refuses the connection, **then** the next host is tried and the message is transmitted at most once.
2. **[002-AC-07] Given** a temporary `4xx` reply, **when** the attempt ends, **then** that recipient is deferred and retried on the schedule until the retry window expires, without affecting recipients already accepted.
3. **[002-AC-08] Given** a permanent `5xx` recipient reply, **when** the attempt ends, **then** that recipient is rejected, an event is recorded, and `5.1.1` also suppresses the address for the tenant.
4. **[002-AC-09] Given** the connection is lost after message data started and before a final reply, **when** the attempt ends or the worker restarts, **then** the recipient is `uncertain` and is never retried automatically.
5. **[002-AC-10] Given** a domain with a null MX, or that does not exist, **when** delivery is attempted, **then** the recipient fails permanently without connecting.
6. **[002-AC-11] (Later) Given** a domain with an MTA-STS policy in `enforce` mode, **when** no candidate host offers a matching verified certificate, **then** nothing is transmitted and the recipient is deferred.

### User Story 3 — Enable direct delivery safely and protect reputation (Priority: P1, MVP) [002-US-03]

As a platform operator, I want the portal to check that the delivery host can really send mail before direct-MX is enabled, and to control sending addresses, warm-up and limits.

**Why this priority**: Direct-MX from an unsuitable network is rejected or damages reputation.
**Independent Test**: With fake DNS, blocklist, echo endpoint and peer, make each preflight check fail in turn and verify enablement is refused; then pass all checks, enable, and verify source address, EHLO and limits.

**Acceptance Scenarios**

1. **[002-AC-20] Given** any preflight check fails or is inconclusive, **when** the operator enables direct delivery, **then** the request is refused and the failing check is shown.
2. **[002-AC-12] Given** no dedicated assignment, **when** a tenant sends directly, **then** an address of the shared pool is used with its configured EHLO name; (Later) with a dedicated pool, only that pool is used.
3. **[002-AC-13] Given** an address whose preflight later fails (for example PTR mismatch or blocklist listing), **when** it is rechecked, **then** it is no longer used and queued mail waits without being rerouted.
4. **[002-AC-14] Given** an address at its daily warm-up cap or a destination at its limit, **when** more messages are due, **then** they wait without consuming an attempt.
5. **[002-AC-15] Given** an operator pauses direct delivery for a tenant, **when** messages are queued, **then** none is transmitted and none is rerouted.
6. **[002-AC-21] Given** the main platform runs where outbound port 25 is blocked, **when** a delivery host outside it is configured, **then** that host claims and sends direct messages while the rest stays in place.

### User Story 4 — Receive asynchronous bounces and complaints (Priority: P2) [002-US-04]

As a tenant, I want bounces (MVP) and abuse reports (Later) that arrive after transmission to update recipient state and suppression.

**Why this priority**: Accepting a message at the remote host does not end its lifecycle.
**Independent Test**: Feed synthetic DSN (and later ARF) reports to `IFeedbackReportHandler` with valid, foreign, expired and forged return-path tokens and verify state, events and suppression.

**Acceptance Scenarios**

1. **[002-AC-16] Given** a report addressed to a valid return-path token, **when** it is a permanent DSN, **then** the recipient becomes `bounced` and `5.1.1` suppresses the address.
2. **[002-AC-17] (Later) Given** a correlated abuse report that is DKIM-verified from an allow-listed feedback provider and whose signed `To` is the platform, **when** it is processed, **then** a complaint event is recorded once, the address is suppressed and the complaint counts toward the automatic pause; any other report changes nothing (002-FR-052).
3. **[002-AC-18] Given** an unknown, expired or mismatching token, **when** a report arrives, **then** no message, suppression or event changes.

### User Story 5 — Be a legitimate sender (Priority: P1, MVP) [002-US-05]

As a tenant administrator, I want the portal to tell me exactly which DNS records each transport needs and whether my sender domain is ready, so that recipients see authenticated, aligned mail.

**Why this priority**: Legitimacy is the third MVP goal.
**Independent Test**: With lab DNS, move a domain through missing, wrong and correct records for each transport; send and verify envelope sender, headers and DKIM at a lab peer.

**Acceptance Scenarios**

1. **[002-AC-22] Given** a sender domain, **when** readiness is shown, **then** it lists each required and recommended record for the tenant's transport with its observed status.
2. **[002-AC-23] Given** direct delivery and a domain missing DKIM, DMARC or the return-path records, **when** a message is submitted, **then** it is refused with `sender_domain_not_ready`.
3. **[002-AC-24] Given** a ready domain, **when** a message is sent directly, **then** the envelope sender is at the domain's return-path host and DKIM is signed with the From domain, so SPF and DKIM both align.
4. **[002-AC-25] Given** a message with one-click unsubscribe, **when** it is received, **then** `List-Unsubscribe` and `List-Unsubscribe-Post` are present and DKIM-signed; **when** the one-click `POST` arrives, **then** later messages with unsubscribe from that sender to that address are refused with `recipient_unsubscribed`.
5. **[002-AC-29] Given** a templated request with hosted unsubscribe whose template uses `{{@unsubscribeUrl}}`, **when** it is accepted and then replayed with the same key, **then** the link is in the rendered content and the headers, and the replay returns the original message without creating another token.

### User Story 6 — Follow messages and send a test from the portal (Priority: P1, MVP) [002-US-06]

As a tenant administrator, I want to list messages, see per-recipient status and send a test message from a configured sender.

**Why this priority**: The MVP is operated from the portal; today no list exists.
**Independent Test**: With Playwright and HTTP tests, send a test message, find it in the list, open its detail and verify tenant isolation, rate limit and audit.

**Acceptance Scenarios**

1. **[002-AC-26] Given** messages of the tenant, **when** the list is filtered by state, sender or time, **then** only the tenant's messages are returned, newest first, without bodies.
2. **[002-AC-27] Given** a message, **when** its detail is opened, **then** recipient states, attempts, reply codes, transport and events are shown; addresses and subject only while the payload is retained.
3. **[002-AC-28] Given** an enabled sender and a ready transport, **when** a test message is sent, **then** it follows the same authorization, suppression, signing and delivery path as API mail and is marked as a portal test.

### Edge Cases

- MX is a CNAME, resolves to no address, to a non-public address, or to more hosts and addresses than the bounds; DNS times out or returns SERVFAIL.
- IPv6-only destination with no IPv6 sending address; IPv4-mapped IPv6 answers.
- Greeting `554`, EHLO unsupported, STARTTLS advertised but handshake fails, injection after the STARTTLS reply, oversized or endless replies, very slow replies.
- Peer `SIZE` smaller than the message; several recipients in one domain.
- Sender, domain, key or tenant revoked, or recipient suppressed, between attempts.
- Credential rotated, configuration changed or policy withdrawn while messages are queued or in flight.
- Process stop, database loss or lease expiry before and after the handoff fence; two delivery nodes claiming concurrently.
- Relay rejects the aligned return path, rewrites it, or modifies signed content.
- Existing SPF or MX on the return-path host; domain with strict SPF alignment.
- Blocklist query refused by the list operator; echo endpoint unreachable; several NAT egress addresses.
- Forged DSN from a recipient who knows the return path; DSN with several recipients; duplicate reports.

## Requirements

`Recipients` means every envelope recipient (To, Cc and Bcc, feature 001).

### Functional Requirements

**Selection and configuration**

- **002-FR-001**: System MUST support the transport kinds `platform_relay`, `tenant_relay` and `direct`, selected per tenant; a tenant has at most one selected kind.
- **002-FR-002**: A platform administrator MUST control which kinds each tenant may select. A tenant administrator selects only among allowed kinds. **Proposed default (review)**: new tenants are allowed `platform_relay` and `tenant_relay`; `direct` requires explicit platform enablement.
- **002-FR-003**: System MUST deny submission with a stable error when no allowed and configured transport is selected. **Proposed default (review)**: the migration records existing tenants as allowed and selected `platform_relay` (current behavior); new tenants start with no selection.
- **002-FR-004**: The transport kind MUST be recorded with each message at durable enqueue and MUST NOT change for that message. System MUST NOT fall back or reroute to another kind. Settings of that kind (credentials, host, pool) are read current at each attempt.
- **002-FR-005**: Tenant relay configuration MUST require host, port, `StartTls` or `ImplicitTls`, username and password, with certificate and hostname validation always on. **Proposed default (review)**: ports 465, 587 and 2525 only.
- **002-FR-036**: A platform administrator MUST be able to view, save and test the platform relay in the portal under the same TLS and authentication rules. **Proposed default (review)**: once saved, it replaces the deployment `EmailSmtp` settings, which otherwise remain the source; private relay addresses require an explicit deployment setting.
- **002-FR-006**: Relay credentials MUST be encrypted at rest with a versioned key separate from the DKIM and Data Protection keys, bound to owner, revision, host, port, TLS mode and username. They are write-only and never logged.
- **002-FR-007**: Every connection to a tenant-supplied or DNS-derived destination MUST resolve first, refuse any non-public address, and connect to a validated address while validating TLS against the host name.
- **002-FR-008**: Configuration changes MUST use optimistic concurrency and produce audit records without secrets. A connection test MUST stop after TLS and authentication (no `MAIL FROM`) and be rate limited.

**Alignment, envelope sender and return path**

- **002-FR-037**: Every message MUST be DKIM-signed with `d=` equal to the verified From domain, whatever the transport. This is the mandatory DMARC alignment baseline, because a relay may replace the envelope sender.
- **002-FR-038**: Each sending domain MUST have a return-path host, `<label>.<domain>`, with an MX to the platform bounce host and an SPF record. **Proposed default (review)**: label `bounce`.
- **002-FR-031**: The aligned envelope sender is `b+<token>@<return-path host>`; the token is random (128 bits), identifies tenant, message and recipient set (one recipient for direct), expires 30 days after completion and appears in no header, log or API response. DSN parameters are requested when the peer offers them.
- **002-FR-039**: Each relay MUST declare a return-path mode: `sender` (envelope sender is the From address) or `aligned` (002-FR-031). Direct always uses `aligned`. A rejected envelope sender is a delivery failure, never a switch to another mode. `aligned` can be saved only while the platform has a bounce host; if that host is removed later, the sender address is used until it returns. One relay transaction carries one token to all its recipients, so with several recipients a report records the bounce but never suppresses an address. **Proposed default (review)**: `sender` for tenant relays; platform relay chosen by the platform administrator. The existing `EmailSmtp:DsnReturnPath` collector mode stays for deployments that use it, and readiness reports that SPF is not aligned.
- **002-FR-040**: System MUST compute, per sender domain and transport, the required and recommended records in the matrix below, provide them to DNS provisioning (005), and evaluate readiness from trusted DNS lookups with a freshness limit of 24 hours. **Proposed default (review)**.
- **002-FR-041**: For `direct`, DKIM, DMARC (any policy, including `p=none`) and return-path MX and SPF are required: submission is refused with `sender_domain_not_ready` and handoff is deferred when they lapse. For relays, DKIM stays required (existing) and other items are warnings. **Proposed default (review)**.

**Headers**

- **002-FR-042**: Messages MUST carry exactly one `From`, `To`, `Subject`, `Date`, `Message-ID` (in the From domain) and `MIME-Version`, a valid DKIM signature, and no header revealing internal hosts, tenants or keys. Sender display names are owned by feature 001; callers cannot set arbitrary headers.
- **002-FR-043**: A send request MAY ask for unsubscribe headers: `custom` (caller HTTPS URL and/or `mailto` address) or `hosted` (service URL, exactly one To recipient and no Cc or Bcc). A custom HTTPS URL MUST accept the RFC 8058 one-click `POST`. `List-Unsubscribe`, and `List-Unsubscribe-Post` whenever there is an HTTPS URL, MUST be DKIM-signed. Nothing is added by default (transactional mail). **Proposed default (review)**.
- **002-FR-044**: A hosted one-click `POST` MUST record an unsubscribe without authentication beyond the unguessable token; `GET` shows a confirmation page and changes nothing. An unsubscribe blocks only later messages that request unsubscribe, for the same tenant, sender address and recipient: the whole request is refused with `409 recipient_unsubscribed` and nothing is enqueued (`recipient_suppressed` takes precedence; replays return the original message). Links stay valid for one year. **Proposed default (review)**.
- **002-FR-050**: The `unsubscribe` values MUST be normalized exactly as in [fingerprint v5](plan.md#fingerprint-v5) before validation of replay, storage, fingerprinting and headers. Fingerprints MUST cover only what the caller sent, never a token or URL generated by the service.
- **002-FR-051**: For a templated request with `unsubscribe`, templates MUST get the link as the system value `{{@unsubscribeUrl}}` (011 system namespace), never from caller variables. A `hosted` link MUST be created after the replay decision and before rendering, and its token persisted only with the accepted message. **Proposed default (review)**.

**Portal operations**

- **002-FR-045**: Tenant administrators MUST be able to list messages (keyset paging; state, sender and time filters) and read per-recipient detail and events, without bodies or attachments. Addresses and subject are shown only while retained.
- **002-FR-046**: Tenant administrators MUST be able to send a test message from an enabled sender to one address, with server-generated content, through the same pipeline, audited, marked as a test and rate limited. **Proposed default (review)**: 10 per hour per tenant.

**Delivery units and handoff**

- **002-FR-009**: System MUST track delivery units. For relay, one unit holds all recipients of a message; for direct, one unit per recipient. **Proposed default (review)**.
- **002-FR-010**: Each attempt MUST re-evaluate current authorization and suppression and MUST record a durable handoff fence after the SMTP session is established and before `MAIL FROM`. Before any unit of a message has been handed off, a suppressed recipient fails the whole message (feature 001); afterwards it fails only that recipient. **Proposed default (review)**: authorization is re-snapshotted per attempt; unrelated version changes (for example periodic DNS refresh) do not cancel queued mail, while a revoked or expired key, disabled sender or domain, or suspended tenant does.
- **002-FR-011**: Every recipient outcome MUST be one of `accepted`, `deferred`, `rejected`, `expired`, `failed` or `uncertain`, with reply code and enhanced status when the peer supplied them and without reply text.
- **002-FR-012**: An outcome is `uncertain` when message data may have reached the peer and no final reply was parsed, including process loss after the fence. `uncertain` MUST NOT be retried or sent through another host or transport.
- **002-FR-013**: A failure that proves the message was not accepted (no message data sent, or a parsed negative reply) MUST be retryable when temporary.
- **002-FR-014**: A permanent rejection of one recipient at `RCPT TO` MUST NOT prevent transmission to accepted recipients of the same transaction, and MUST be reported per recipient.
- **002-FR-015**: The message status MUST be derived from its units: non-terminal while any unit is non-terminal; otherwise `uncertain` if any is uncertain; otherwise `accepted_by_transport` if any is accepted; otherwise `failed`.

**Retry and expiry**

- **002-FR-016**: Temporary failures MUST be retried after 1, 5, 15 and 30 minutes, 1, 2 and 4 hours, then every 4 hours, with ±10% jitter. **Proposed default (review)**.
- **002-FR-017**: The retry window MUST end 120 hours after acceptance, with a tenant setting between 1 and 120 hours; an expired unit fails with reason `expired`. **Proposed default (review)**, consistent with RFC 5321 §4.5.4.1.
- **002-FR-018**: DKIM signing MUST happen at each attempt with the current active key. `Message-ID` and `Date` stay the same across attempts.

**Direct-MX engine**

- **002-FR-019**: MX resolution MUST follow RFC 5321 §5.1: preference order with random choice among equals, CNAME handling, implicit MX only when no MX record exists, no address fallback when MX records exist. A null MX (RFC 7505) and NXDOMAIN are permanent failures; DNS errors and timeouts are temporary.
- **002-FR-020**: Candidate hosts and addresses MUST be bounded. **Proposed default (review)**: at most 5 hosts and 10 addresses per attempt.
- **002-FR-021**: System MUST support IPv4 and IPv6, using only address families for which the selected pool has a verified sending address. **Proposed default (review)**: within one MX host, IPv4 is tried first; IPv6 sending is optional.
- **002-FR-022**: Without a stricter policy, System MUST use STARTTLS whenever offered (TLS 1.2 or later), without requiring a valid certificate. **Proposed default (review)**: if STARTTLS is not offered, or the handshake fails, delivery continues in clear text and the outcome records that TLS was not used.
- **002-FR-023** (Later): System MUST enforce MTA-STS (RFC 8461): discover, fetch safely, cache up to `max_age`, require verified TLS to a matching MX in `enforce` mode, record only in `testing` mode, and keep a cached `enforce` policy when refresh fails. TLSRPT is out of scope.
- **002-FR-024** (Later): DANE (RFC 7672) MUST be applied when the delivery role has a trusted validating resolver: authenticated usable TLSA records make TLS mandatory and matching (usages 2 and 3) and take precedence over MTA-STS; lookup failure for a signed zone defers. Without such a resolver it is disabled and documented as unsupported.
- **002-FR-025**: The SMTP client MUST bound reply size and line count, enforce per-phase timeouts, reject data received before the TLS handshake and never log protocol traffic. **Proposed default (review)**: connect 30 s, commands 60 s, final reply after data 5 minutes.

**Preflight, sending identity and limits**

- **002-FR-047**: The portal MUST run a preflight from each delivery node for each sending address: (1) outbound TCP 25 greeting from configured probe domains' MX hosts, without `MAIL`; (2) observed public egress address equals the configured one, plus operator confirmation that it is a reserved static address; (3) PTR of the address equals the EHLO name and the EHLO name resolves back to it; (4) not listed on the configured blocklists, a refused or failed query counting as inconclusive; (5) the bounce host accepts a probe return-path recipient; (6) the platform SPF include authorizes the address; (7) required keys are available.
- **002-FR-048**: Direct delivery MUST NOT be enabled unless at least one address passed every check within 24 hours. Only passing addresses are used; checks repeat at least daily and fail closed. There is no override outside non-production lab configuration. **Proposed default (review)**: probe domains and blocklist zones are platform settings, the default zone being Spamhaus ZEN, whose usage terms and query key the operator must satisfy.
- **002-FR-049**: The `delivery` role MUST be able to run on a separate host outside the main environment, with private connectivity and verified TLS to PostgreSQL and content storage, its restricted database capability and protected key files. It claims only the kinds it is configured for. No database endpoint is exposed publicly.
- **002-FR-026**: System MUST manage IP pools with addresses (public address, local bind address, EHLO name, enabled, warm-up). One shared pool is the default; (Later) a platform administrator may assign a dedicated pool to a tenant. A node uses only addresses it is configured to own.
- **002-FR-027**: A sending address MUST be used only while its preflight passes (002-FR-048).
- **002-FR-028**: System MUST enforce concurrency and rate limits across nodes per destination and address, per address, per node and per tenant, and back off a destination that signals throttling (`421`, `4.7.x`). **Proposed default (review)**: 2 concurrent sessions and 30 messages/minute per destination domain and address; 20 sessions per address; 10 concurrent and 100 attempts/minute per tenant.
- **002-FR-029**: System MUST apply configurable daily warm-up caps per address. Waiting for a limit or cap MUST NOT consume an attempt. **Proposed default (review)**: 50, 100, 200, 400, 600, 1000, 1500 (days 1–7), 3000, 10000, 25000, 50000 (weeks 2–5), then none.
- **002-FR-030**: A platform administrator MUST be able to pause and resume direct delivery for a tenant or an address without rerouting messages. The automatic pause for failed addresses and complaints is specified in [015](../015-sending-limits/spec.md).

**Feedback and safety**

- **002-FR-032**: Synchronous outcomes MUST be recorded as internal mail events. The service MUST NOT send DSN email messages for API submissions.
- **002-FR-033**: System MUST provide `IFeedbackReportHandler` for the inbound listener (004): it recognizes return-path and feedback recipients, parses the report as untrusted content, correlates it by return-path token and applies it idempotently and only to the token's recipients. DSN is MVP; ARF is 002-FR-052. Only `failed` `5.1.1` suppresses from a DSN. A complaint suppresses only when the report is DKIM-verified from an allow-listed feedback provider; otherwise it is only counted and logged, without suppression, `email.complained` event or pause count. **Proposed default (review)**: the allow list is a platform setting, empty until the operator registers feedback loops.
- **002-FR-052**: Complaint reports (ARF, RFC 5965) MUST be received at `fbl@<bounce host>` and on a valid return-path address. A report MUST have effect only with a valid DKIM signature whose `d=` is on the operator's list of feedback providers (`domain`, or `domain from@address` to require that `From` too; at most 20; empty by default), whose one signed `To` is `fbl@<bounce host>` or a report address the operator lists (at most 20; empty by default), only with `Feedback-Type` `abuse` or `fraud`, and only about a message the platform handed over in the last 30 days, found by a return-path token or platform `Message-ID` in signed content, never by the address the report is delivered to. A reported `From` that is shown and ambiguous MUST be refused. When `Original-Rcpt-To` names a recipient of the message, only that one MAY be taken, and only if the message was handed over to it; otherwise the only recipient handed over, else none. SMTP submission MUST replace a client `Message-ID` of the platform's form. A report that could count and cannot be checked now, also for lack of a resolver, MUST be answered with a temporary failure. Once per message and recipient: suppression with reason `complaint`, which the organization cannot release; `email.complained` event; one complaint toward the automatic pause (015-AC-19). Reports are untrusted, bounded input and nothing of them but signing domain names is stored or logged. **Proposed default (review)**: at most 10 MiB, of which 128 KiB are read. [ADR 0279](../../adr/0279-spam-complaints.md), [operator guide](../../docs/spam-complaints.md).
- **002-FR-034**: Status, events, logs and telemetry MUST NOT expose payload, credentials, tokens, reply text or unbounded destination labels.
- **002-FR-035**: The delivery role and every capability of this feature MUST be disabled by default and use restricted database capabilities.

### Alignment matrix

| Item | `platform_relay` / `tenant_relay`, mode `sender` | relay, mode `aligned` | `direct` |
|---|---|---|---|
| Envelope sender (Return-Path) | From address | `b+<token>@bounce.<domain>` | `b+<token>@bounce.<domain>` |
| SPF record | On the From domain, authorizing the relay (provider's include) | On `bounce.<domain>`, authorizing the relay | On `bounce.<domain>`: `v=spf1 include:<platform SPF host> ~all` |
| SPF alignment | Aligned (same domain) if the relay keeps the envelope | Relaxed alignment if the relay keeps the envelope | Relaxed alignment |
| DKIM | Service signature, `d=<domain>`; relay must not alter signed content | Same | Same |
| DMARC | Passes by DKIM, also by SPF when aligned | Same | Passes by both; strict SPF alignment (`aspf=s`) relies on DKIM |
| DMARC record | Recommended | Recommended | Required |
| Return-path MX | None (bounces go to the From mailbox) | Required to receive bounces | Required |
| PTR / EHLO | Relay provider's responsibility | Relay provider's | Platform: checked by preflight |
| TLS to next hop | Mandatory, verified | Mandatory, verified | Opportunistic (policies Later) |

A relay provider's own domain verification or its own extra DKIM signature is outside this service.

### Key Entities

- **Transport policy**: platform-owned per tenant: allowed kinds, limits, pause state, (later) dedicated pool.
- **Transport configuration**: tenant-owned selected kind, relay settings, protected credential, return-path mode, retry window, revision.
- **Platform delivery settings**: platform relay, bounce host, SPF include host, return-path label, probe domains, blocklist zones, direct availability, public HTTPS base URL for hosted unsubscribe (without it `hosted` is refused with `unsubscribe_unavailable`).
- **Sender readiness**: per domain and kind, the required records and their last observation.
- **Complaint**: tenant, message, recipient (or none) and the trusted signing domain, once each.
- **Delivery unit**: tenant/message/recipient set, kind, state, attempts, schedule, expiry, lease, last codes, return-path token.
- **Unsubscribe**: token hash, tenant, sender address, recipient and expiry; recorded unsubscribes with their time.
- **IP pool / sending address / delivery node / preflight result**.
- **Destination state**: shared counters, session slots and cool-down.

## Contracts

| Contract | Direction | Definition |
|---|---|---|
| `ITransportSelector` | owned | `SelectAsync(tenantId)` returns the current selection; `ResolveAsync(tenantId, kind)` revalidates the kind recorded on a message and never substitutes another. Result: `Selected`, `NotConfigured`, `NotAllowed` or `Unavailable`; the selection carries `TransportKind`, revisions, pool, return-path mode and retry window. |
| `IDeliveryTransport` | owned | Delivers one signed message to one route, returns per-recipient outcomes, calls `beginHandoff` after session setup and before `MAIL FROM`, and sends nothing if it returns false. |
| `ReturnPathAddress` | owned | Return-path address codec. |
| `IFeedbackReportHandler` | owned, called by 004 | `AcceptsRecipientAsync(address)` at `RCPT`; `HandleAsync(recipientAddress, rawStream)` returns `Applied`, `Ignored`, `Rejected` or `Retry`. Parsing, correlation, trust, suppression and events are decided here, not by the listener. |
| Sender DNS requirements | owned, used by 005 | Per domain: name, type, value, purpose, required or recommended. 005 composes and publishes them; SPF merge and approval rules are 005's. |
| `PublicAddressPolicy` | owned, used by 003 | Public address classification. |
| Bounce listener | **needed from 004 (bounce-only MVP slice)** | SMTP listener, without mailbox features, that routes return-path hosts (`<label>.<domain>`) and the feedback address to `IFeedbackReportHandler`. |
| `IDnsLookup` | needed from 005 (port owner) | All MX, A, AAAA, TXT and PTR lookups (later TLSA). 002 needs results that distinguish no data, non-existent name and temporary failure, and an authenticated-data flag; no second DNS port is defined. |
| Mail event outbox and event reader | needed from 003 (MVP part) | Transactional append and tenant-scoped read by message. |
| Content, envelope (To/Cc/Bcc, Reply-To), HTML dispatch fix, `SIZE` outcome | needed from 001 | Dispatch must accept the composer's MIME shapes and stream content. |
| Template rendering, `IHostedUnsubscribeLinks` | 011 renders; 002 owns the link | See [templates and the hosted link](plan.md#templates-and-the-hosted-link). |
| Deployment | 007 | Must package `MailHost delivery` and the bounce listener in the MVP, on Azure or a separate host. |

## Success Criteria

- **002-SC-001**: For each of the three kinds, a synthetic message is delivered only through that kind, including when it is unavailable.
- **002-SC-002**: A disconnect test at every protocol phase, and a process kill on both sides of the fence, produce zero duplicate transmissions.
- **002-SC-003**: Every recipient reaches a terminal state within the retry window plus one scheduling interval.
- **002-SC-004**: No stored credential, token or payload appears in API responses, logs or telemetry in redaction tests.
- **002-SC-005**: Interoperability with a Postfix peer (TLS, DKIM verification, 4xx then success, 5xx, DSN) is recorded before any external send.
- **002-SC-006**: Direct-MX is not enabled for production until the preflight passes and the MVP external acceptance tasks are recorded.
- **002-SC-007**: For relay and direct, mail received at independent mailbox providers shows DKIM and DMARC pass, and SPF pass with alignment for direct.

## Assumptions and Boundaries

- Open and click tracking, BIMI, ARC, TLSRPT, SMTPUTF8 recipients, arbitrary caller headers and SMTP connection reuse are out of scope.
- The service sends ASCII seven-bit MIME.
- **Outbound port 25 on Azure** ([Microsoft Learn](https://learn.microsoft.com/en-us/troubleshoot/azure/virtual-network/troubleshoot-outbound-smtp-connectivity), updated 2026-07-16, verified by the product owner): from virtual machines, scale sets and Azure Firewall it is not blocked only for Enterprise Agreement and MCA-E subscriptions (Enterprise Dev/Test can request removal); other subscription types are blocked. App Service and Functions can use port 25 through virtual network integration; other PaaS services are unsupported. Authenticated relay on port 587 is unrestricted.
- **Proposed default (review)**: on Azure the `delivery` role runs on a VM or scale set with a static public address that can carry reverse DNS; if the subscription cannot send on 25, it runs on a separate host elsewhere (002-FR-049) or the deployment uses relays only.
- Other clouds restrict port 25 too. An open port and a passing preflight do not imply inbox placement; reputation, warm-up, feedback loops and blocklist removal remain operator work.

## Existing Behavior and Gap

- One deployment-wide authenticated TLS relay: `src/backend/Infrastructures/Email/MailKitEmailTransport.cs`, `SmtpRelayOptions.cs`, `src/backend/Applications/Email/SmtpRelayConfiguration.cs`, [ADR 0053](../../adr/0053-mailkit-tls-relay.md). No tenant selection, portal relay configuration, direct-MX, IP pool or MX resolution.
- `Business/Email/EmailTransport.cs` returns only `Accepted` or `Uncertain`; a connection refused after begin is never retried ([ADR 0057](../../adr/0057-outbox-dispatch-orchestration.md)).
- The outbox is per message with at most 5 attempts (`AdministrationMigration038.cs`). No per-recipient states, message list or admin test send.
- The handoff fence compares versions captured at enqueue, including `email_domains.verification_version`, which the DNS refresh claim increments (`AdministrationMigration013.cs`, `AdministrationMigration024.cs`); multi-day retries would be cancelled (002-FR-010). Since schema 42 the fence compares an authorization epoch instead ([ADR 0255](../../adr/0255-authorization-epoch-send-fence.md)); per-attempt recipient units and suppression are still open.
- Envelope sender is the From address or the global `EmailSmtp:DsnReturnPath`; no per-domain return path. DKIM signing covers no `List-Unsubscribe` header and the transport refuses extra headers (`DkimMimeSigner.cs`, `MailKitEmailTransport.MatchesEnvelope`).
- That envelope check accepted only a single `text/plain` body, so HTML messages were not sent. The fix is owned by feature 001 and was delivered in commit `c3c3442` (reported: `Domains.Tests` 116 passed; `Applications.Tests` 429 passed, 2 skipped; TLS lab including `smtp-html` and `smtp-alternative` with independent DKIM verification). No real relay was tested.
- Publication diagnostics cover only SPF/DMARC presence (`Domains/Email/PublicationDiagnostics.cs`).
- Trusted DSN processing and suppression exist (`TrustedDsnApplication.cs`, `CorrelatedDsnIntake.cs`, `DsnCollector`, [ADR 0060](../../adr/0060-trusted-dsn-classification.md)–[0062](../../adr/0062-smtp-dsn-envid.md)); no ARF processing (added later, 002-FR-052).

## Open Questions for the Product Owner

To be tracked with OQ-009 in [`questioni-aperte.md`](../questioni-aperte.md). Lab work is not blocked; 1–3 block production direct-MX.

1. Which Azure subscription type will be used? If it cannot send on port 25, where does the external delivery host run and who operates it?
2. Who owns PTR, abuse mailbox, blocklist removal and (later) feedback-loop registrations?
3. Which platform domain hosts the EHLO names, bounce host, SPF include and unsubscribe links?
4. Who may enable direct-MX for a tenant and under which abuse terms?
5. Will the MVP send bulk or marketing mail? If not, hosted unsubscribe could move after the MVP.

## Verification

Domain and use-case tests map to 002-AC-01–28 in [tasks](tasks.md); the scripted peer and Postfix lab cover protocol behavior; external acceptance covers real networks. See [plan](plan.md) and record evidence in [`evidenze.md`](../evidenze.md).
