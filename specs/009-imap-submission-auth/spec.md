# Feature Specification: IMAP, SMTP submission and mail authentication

**Feature Directory**: `specs/009-imap-submission-auth`
**Created**: 2026-12-24
**Status**: Draft — after the MVP (the MVP has no IMAP or submission)
**Input**: ADR 0252: in-house .NET IMAP and submission servers; tenant OIDC (`OAUTHBEARER`/`XOAUTH2`) and service-managed app passwords

"Proposed default (review)" marks a value chosen so that work is not blocked.

## User Scenarios & Testing

### User Story 1 — Authenticate safely (Priority: P1) [US-009-01]

As a mailbox user, I want app passwords or my organization's identity provider to give my client access, revocable at any time.

**Why this priority**: Every other capability depends on it, including the mailbox REST API.
**Independent Test**: Issue, use, revoke app passwords; validate tokens from two synthetic issuers for two tenants; drive brute-force and malformed-token cases.

**Acceptance Scenarios**

1. **009-AC-01** **Given** an app password with `imap` scope, **when** used for submission, **then** it is refused.
2. **009-AC-02** **Given** a token valid for tenant A's issuer, **when** presented for a tenant B address, **then** authentication fails.
3. **009-AC-03** **Given** repeated failures, **when** thresholds are reached, **then** attempts are throttled on every node with responses that do not reveal whether the account exists.
4. **009-AC-04** **Given** a revoked credential, disabled principal or suspended tenant, **when** an open session issues its next command or within 60 seconds, **then** the session ends.
5. **009-AC-13** **Given** a mail user with a mailbox, **when** an administrator creates an app password for them, **then** their Inbox holds a notice without any secret; a user without a mailbox gets no password.

### User Story 2 — Use standard IMAP clients (Priority: P1) [US-009-02]

As a mailbox user, I want to synchronize, read, organize, search and get new-mail notification from common IMAP clients.

**Why this priority**: IMAP access is an agreed product capability.
**Independent Test**: MailKit `ImapClient` suite and imaptest against two server nodes sharing one database.

**Acceptance Scenarios**

1. **009-AC-05** **Given** a selected folder, **when** mail arrives through another node, **then** an idling client is notified and can fetch it.
2. **009-AC-06** **Given** concurrent sessions, **when** one expunges or changes flags, **then** others are told only at permitted points and sequence numbers stay consistent.
3. **009-AC-07** **Given** a reconnecting client with a cached UIDVALIDITY and MODSEQ, **when** it resynchronizes, **then** it receives exactly the changes.
4. **009-AC-08** **Given** read-only access to a shared mailbox, **when** a change is attempted, **then** `NO [NOPERM]` is returned and nothing changes.

### User Story 3 — Submit mail from a client (Priority: P1) [US-009-03]

As a mailbox user, I want to send from my client over 587 or 465 with my permitted addresses only.

**Why this priority**: A mail client is unusable without submission.
**Independent Test**: MailKit `SmtpClient` against the `submission` role with a synthetic transport.

**Acceptance Scenarios**

1. **009-AC-09** **Given** an authenticated client and an authorized address, **when** it submits, **then** `250` is returned only after durable enqueue.
2. **009-AC-10** **Given** an envelope or header `From` the principal may not use, **when** submitted, **then** it is refused and nothing is enqueued.
3. **009-AC-11** **Given** no TLS on 587, **when** `AUTH` or `MAIL` is sent, **then** it is refused and no credential is processed.

### User Story 4 — Configure clients automatically (Priority: P2) [US-009-04]

As a mailbox user, I want my client to discover server settings from my address.

**Why this priority**: Reduces setup errors and support load.
**Independent Test**: Request each discovery format and check schema, and that unknown addresses answer identically.

**Acceptance Scenarios**

1. **009-AC-12** **Given** an active mail domain, **when** a client requests autoconfig or autodiscover, **then** correct TLS endpoints are returned without revealing whether the address exists.

### Edge Cases

- Oversized, non-synchronizing or lying literals; NUL and bare LF; CRLF in folder names; deeply nested search keys; huge sequence sets; partial fetch out of range.
- Pre-authentication floods, slow clients, idle beyond timeout, thousands of connections for one principal.
- Credentials with non-ASCII or separators; malformed SASL base64; `alg=none`, symmetric algorithm, unknown `kid`, expired, wrong audience, oversized token; identity provider or JWKS unavailable.
- Folder deleted or renamed while selected; mailbox grant revoked while selected; UIDVALIDITY change; object store unavailable during `FETCH`; over quota on `APPEND`; scanner unavailable.

## Requirements

### Functional Requirements — authentication

- **009-FR-001**: The login identifier is the principal's primary mailbox address; its domain selects the tenant. Tenant and principal are never taken from any other client input.
- **009-FR-002**: App passwords MUST be server-generated with at least 128 random bits, shown once, stored only as digests, compared in fixed time, named, scoped (`imap`, `smtp`, `rest`), revocable, with last-use time. Proposed default (review): no forced expiry, optional expiry, 20 active per principal. There are no user-chosen mail passwords.
- **009-FR-003**: App passwords are issued by the tenant administrator or by the user authenticated with OIDC through the API; each issuance and revocation is audited. A tenant administrator MAY create one for any mail user of the organization (decided by the product owner on 2026-12-25, OQ-031), on the condition of 009-FR-032.
- **009-FR-032**: The user MUST be told when an administrator creates an app password for them. A server-generated message with no part of the password (name, permissions, creation and expiry, what to do if unexpected; English and Italian) is put in the Inbox of the user's own mailbox, in the same transaction as the password, whatever the quota. A user without a mailbox of their own, or a server without content storage, gets no password (`mail_user_without_mailbox`, `mail_notice_unavailable`). A revocation by an administrator is told the same way, best effort, and is never refused or delayed for it. The portal states this before the administrator creates one. The notice is an ordinary message: whoever can change the mailbox, including with the new password, can delete it; the audit trail is the lasting record.
- **009-FR-004**: Each tenant MAY configure one or more OIDC issuers (HTTPS issuer, audiences, required scope, allowed algorithms). Tokens MUST be validated for signature from discovered keys, exact issuer, audience, expiry and not-before (60 s skew), allowed asymmetric algorithm and scope.
- **009-FR-005**: Principals MUST be linked by `(issuer, subject)`. Proposed default (review): first link by a verified `email` claim equal to the principal address is off unless the tenant enables it.
- **009-FR-006**: Discovery and key retrieval MUST be HTTPS only, block private, loopback and link-local destinations unless operator-allowlisted, bound size and time, cache keys, and rate-limit refresh on unknown `kid`. Provider outage denies new token logins only.
- **009-FR-007**: Mechanisms: SASL `PLAIN`, `OAUTHBEARER` (RFC 7628), `XOAUTH2`; IMAP `LOGIN`; SMTP `AUTH LOGIN`. All only over TLS.
- **009-FR-008**: Failures MUST be throttled with distributed counters by account+source, source and account. Proposed default (review): 10, 100 and 100 failures per 15 minutes with growing delay; 3 failures end a connection. No permanent lockout.

### Functional Requirements — IMAP

- **009-FR-009**: The `imap` role of `MailHost` is disabled by default and serves implicit TLS on 993 (container port 9930, 007 contract). Proposed default (review): no cleartext port 143.
- **009-FR-010**: The server MUST implement the IMAP4rev1 (RFC 3501) commands: `CAPABILITY`, `NOOP`, `LOGOUT`, `AUTHENTICATE`, `LOGIN`, `SELECT`, `EXAMINE`, `CREATE`, `DELETE`, `RENAME`, `SUBSCRIBE`, `UNSUBSCRIBE`, `LIST`, `LSUB`, `STATUS`, `APPEND`, `CHECK`, `CLOSE`, `EXPUNGE`, `SEARCH`, `FETCH`, `STORE`, `COPY`, `UID`.
- **009-FR-011**: A capability MUST be advertised only when its tests and interoperability checks pass. The target list is:

| State | Capabilities |
|---|---|
| Pre-authentication | `IMAP4rev1` `IMAP4rev2` `SASL-IR` `AUTH=PLAIN` `AUTH=OAUTHBEARER` `AUTH=XOAUTH2` `LITERAL-` `ID` |
| Authenticated | the above without `AUTH=*`, plus `ENABLE` `IDLE` `NAMESPACE` `UNSELECT` `CHILDREN` `UIDPLUS` `MOVE` `SPECIAL-USE` `LIST-EXTENDED` `LIST-STATUS` `ESEARCH` `SEARCHRES` `BINARY` `STATUS=SIZE` `UTF8=ACCEPT` `QUOTA` `QUOTA=RES-STORAGE` `QUOTA=RES-MESSAGE` `APPENDLIMIT=<n>` `CONDSTORE` `QRESYNC` |

- **009-FR-012**: `IMAP4rev2` (RFC 9051) MUST be advertised only when its complete mandatory behavior is implemented; until then the server is IMAP4rev1 with extensions. "Subset" means no optional RFC 9051 extension beyond the table.
- **009-FR-013**: Proposed default (review): `CONDSTORE` is implemented first, `QRESYNC` after it (RFC 7162). Not provided: `ACL`, `METADATA`, `NOTIFY`, `COMPRESS`, `SORT`, `THREAD`, `CATENATE`, `OBJECTID`, `URLAUTH`, `MULTIAPPEND`.
- **009-FR-014**: ACL stance: no RFC 4314 commands; rights are managed through 008. Access is enforced on every command and read-only selection is reported.
- **009-FR-015**: Namespaces: personal `""` and shared `"Shared/"` containing `Shared/<address>/…` for granted mailboxes, delimiter `/`. IMAP4rev1 names use modified UTF-7.
- **009-FR-016**: `IDLE` MUST push new messages, flag changes and expunges using `LISTEN/NOTIFY` with a polling fallback of at most 30 seconds. Idle timeout is at least 30 minutes.
- **009-FR-017**: UID, UIDVALIDITY, MODSEQ, flags and quota MUST come from the 008 store; the session keeps only its sequence-number view. No server-local state is required to reconnect to another node.
- **009-FR-018**: Parsing MUST be bounded. Proposed default (review): line 8 KiB before and 64 KiB after authentication; literal 1 KiB before authentication and the append limit after; non-synchronizing literals up to 4096 octets; search depth 20; sequence sets 1,000 ranges; 10 consecutive bad commands end the session. Over-limit non-synchronizing literals close the connection.
- **009-FR-019**: Server output MUST be encoded so that stored data cannot inject responses.
- **009-FR-020**: `APPEND` MUST enforce quota, size and the tenant scan policy on the whole message (`NO [UNAVAILABLE]` when required scanning is unavailable), per 008-FR-019 including its clamd minimum of 80M.
- **009-FR-021**: Content MUST be streamed with integrity verification; a storage failure yields `NO [UNAVAILABLE]` or closes the connection rather than sending truncated data as complete.

### Functional Requirements — submission

- **009-FR-022**: The `submission` role, disabled by default, serves 587 with mandatory `STARTTLS` and 465 with implicit TLS (container ports 5870 and 4650, 007 contract; RFC 6409, RFC 8314), reusing the 004 SMTP engine. It advertises `SIZE`, `PIPELINING`, `8BITMIME`, `ENHANCEDSTATUSCODES`, `STARTTLS` (587 before TLS) and `AUTH` (only after TLS). Stances for `SMTPUTF8`, `CHUNKING`, `DSN`, bare LF and pipelining injection equal 004.
- **009-FR-023**: `MAIL`, `RCPT` and `DATA` require authentication. The envelope sender and header `From` MUST be an address with `send-as` for the principal; alias send-as requires an explicit grant. Refusals: `553 5.7.1` envelope, `550 5.7.1` header.
- **009-FR-024**: Accepted messages MUST pass 008 `IMailboxSubmission` (header policy, suppression, hold, rate limits, whole-message scan under 008-FR-019) into the outbox before `250`; temporary failures return `451`, required-scanner outage `451 4.7.1`. Suppressed recipients are refused at `RCPT`; recipients beyond the outbox limit of 20 get `452 4.5.3` and the size limit is the 001 composed MIME ceiling (both Proposed default (review)).
- **009-FR-025**: Port 25 never offers `AUTH`, and submission never accepts unauthenticated mail or acts as an open relay.
- **009-FR-026**: SMTP has no idempotency: a client retry after a lost reply may send twice; this MUST be documented and never "repaired" by silent content deduplication.

### Functional Requirements — discovery, TLS, operations

- **009-FR-027**: The web application MUST serve Mozilla autoconfig (`/mail/config-v1.1.xml` and `/.well-known/autoconfig/...`) and Outlook Autodiscover XML for active mail domains, without authentication data and without account enumeration.
- **009-FR-028**: SRV, autoconfig and autodiscover records come from the 005 desired record set, whose proposed values this feature confirms; this feature supplies `IDomainMailCapabilities` for submission, IMAP and autodiscovery, and uses the `MailPlatform` host names. Proposed default (review): a downloadable Apple configuration profile is deferred.
- **009-FR-029**: All listeners MUST obtain certificates from the 006 `ICertificateSource` (`CertificateUsage.Submission`/`Imap`) by SNI, reload without restart, require TLS 1.2+, and fail readiness without a default certificate. Health, drain and PROXY protocol follow the 007 host contract.
- **009-FR-030**: Connections MUST be bounded per source, principal and node. Proposed default (review): 30 per principal, 50 per source, 2,000 IMAP per node.
- **009-FR-031**: `imap`, `submission` and authentication use separate restricted database capabilities. Logs and telemetry MUST NOT contain credentials, tokens, addresses, commands with arguments, or content; protocol logging is not available.

### Key Entities

- **App password**: Principal, public label, digest, scopes, expiry, revocation, last use.
- **Tenant identity provider**: Issuer, audiences, scope, algorithms, linking policy, enabled.
- **External identity link**: `(issuer, subject)` to principal.
- **Authentication throttle**: Hashed keys and windows.
- **IMAP session**: Ephemeral selected folder, sequence view, enabled extensions.

## Success Criteria

- **009-SC-001**: The MailKit client suite and imaptest run without protocol errors or state inconsistencies against two nodes.
- **009-SC-002**: No accepted credential or content appears in captured logs.
- **009-SC-003**: Malformed-input fuzzing causes no crash, unbounded memory or unauthenticated data access.
- **009-SC-004**: Thunderbird, Outlook and Apple Mail complete setup, sync, search, move, draft, send and idle in external acceptance, with app passwords.

## Assumptions and Boundaries

- Depends on: 008 (principals, access, store, submission), 004 (SMTP engine), 006 (certificates, including autoconfig host names), 001 (scanner), 002 (transport, `MailHost`), 005 (DNS), 007 (host contract).
- Common desktop and mobile clients offer OAuth only for providers built into them; custom tenant OIDC is expected to work with custom or configurable clients, and app passwords are the supported path for mainstream clients.
- Out of scope: POP3, JMAP, ManageSieve, webmail, an own OAuth authorization server.

## Existing Behavior and Gap

- There is no IMAP, submission or mail-user authentication.
- Administrator sessions (`docs/security.md`, ADR 0004) and API keys (`Domains/Email/ApiKeyCredential.cs`, `ApiKeyIngress.cs`) provide patterns for digests, fixed-time comparison and persistent throttling; they are separate identities and are not reused as mail credentials.
- TLS today is for the HTTPS edge (`Applications/Administration/PrivateBackendTls.cs`); no SNI certificate source.
- `deploy/nginx/nginx.conf` proxies only the email API; discovery and mailbox paths need new locations.

## Verification

`Domains.Tests/Mail`, `MailHost.Tests/{Imap,Submission}`, `Applications.Tests/Mail`, `src/frontend/tests/mail-credentials.spec.ts`, the interoperability lab and external acceptance. See [plan.md](plan.md), [tasks.md](tasks.md), ADR 0252.
