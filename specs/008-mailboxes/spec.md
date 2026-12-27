# Feature Specification: Tenant mailboxes

**Feature Directory**: `specs/008-mailboxes`
**Created**: 2026-12-24
**Status**: Draft — after the MVP (the MVP has no mailboxes)
**Input**: ADR 0252: mailboxes, aliases, shared mailboxes, catch-all, folders, quota, search and retention; content in object storage, state in PostgreSQL

This feature owns `IRecipientDirectory` and the mailbox store contract. "Proposed default (review)" marks a value chosen so that work is not blocked.

## User Scenarios & Testing

### User Story 1 — Provision addresses (Priority: P1) [US-008-01]

As a tenant administrator, I want to enable receiving on a verified domain and create mailboxes, aliases, shared mailboxes and a catch-all.

**Why this priority**: Without a directory no mail can be accepted.
**Independent Test**: Through the admin API with a synthetic domain, onboard inbound, create each address type and resolve recipients; verify collisions and cross-tenant access are refused.

**Acceptance Scenarios**

1. **008-AC-01** **Given** a verified, enabled domain with a postmaster target, **when** the administrator publishes the shown MX record and it is verified, **then** inbound becomes active; otherwise it stays pending.
2. **008-AC-02** **Given** an address already used by a mailbox or alias, **when** another is created, **then** it is refused.
3. **008-AC-03** **Given** another tenant's domain, mailbox or principal ID, **when** used in any request, **then** it is not found and nothing changes.

### User Story 2 — Hold mail with stable identifiers (Priority: P1) [US-008-02]

As a mail client, I want folders, flags and identifiers that stay consistent across sessions and nodes.

**Why this priority**: IMAP and API correctness depend on it.
**Independent Test**: Run concurrent append, flag, copy, move and expunge operations against PostgreSQL and check identifier invariants and quota totals.

**Acceptance Scenarios**

1. **008-AC-04** **Given** concurrent writers, **when** messages are added, **then** UIDs are unique and ascending per folder and MODSEQ values become visible in increasing order.
2. **008-AC-05** **Given** a deleted and recreated folder, **when** selected, **then** its UIDVALIDITY is greater than before.
3. **008-AC-06** **Given** a mailbox at quota, **when** a message is appended or copied, **then** it is refused without partial state.

### User Story 3 — Read, search and organize through the API (Priority: P1) [US-008-03]

As a mailbox user, I want to list, search, download and manage my mail through a REST API, including shared mailboxes I was granted.

**Why this priority**: The API is an agreed access path beside IMAP.
**Independent Test**: With test OIDC tokens, exercise every endpoint as owner, reader, editor and stranger.

**Acceptance Scenarios**

1. **008-AC-07** **Given** a user with read access to a shared mailbox, **when** they attempt a change, **then** it is refused; after revocation they cannot read.
2. **008-AC-08** **Given** stored mail, **when** searched by sender, subject, date, flags or text, **then** only messages of the authorized mailbox match.

### User Story 4 — Send as a mailbox (Priority: P2) [US-008-04]

As a mailbox user, I want to send from my address or a shared address through the same durable outbox, with Sent copy and failure notice.

**Why this priority**: A mailbox must be able to reply.
**Independent Test**: Send through the API with a synthetic transport; verify authorization fence, DKIM, status, Sent entry and local failure notice.

**Acceptance Scenarios**

1. **008-AC-09** **Given** send-as permission, **when** a message is submitted, **then** it is durably enqueued, signed and dispatched; `To`, `Cc` and `Bcc` are delivered and `Bcc` is not visible to others.
2. **008-AC-10** **Given** permission, mailbox, domain or tenant is withdrawn before handoff, **when** the worker begins handoff, **then** the message fails closed.
3. **008-AC-11** **Given** permanent delivery failure, **when** recorded, **then** a locally generated notice appears in the originating mailbox's Inbox.

### User Story 5 — Retain and delete (Priority: P2) [US-008-05]

As a tenant administrator, I want deletion and retention to remove data predictably and recoverably.

**Why this priority**: Privacy obligations and storage cost.
**Independent Test**: With a controllable clock, run maintenance and verify rows, quota and objects, including shared content references.

**Acceptance Scenarios**

1. **008-AC-12** **Given** a message referenced by two mailboxes, **when** one expunges it, **then** the content remains; after the last reference and grace period it is deleted.
2. **008-AC-13** **Given** a deleted mailbox within the recovery window, **when** restored, **then** its content returns; after the window it is purged.

### Edge Cases

- Case variants and plus-addressing; alias pointing to disabled or deleted mailboxes; alias of an alias (refused); catch-all capturing reserved names.
- Folder names with delimiter, control characters, Unicode normalization variants, `INBOX` case, rename into own child, maximum depth and count.
- UID or MODSEQ exhaustion, concurrent expunge and move, tombstone horizon older than a client's last sync.
- Domain disabled, released or proof expired; tenant suspended; principal disabled; OIDC subject rebound.
- Attachment download of hostile content types and filenames; malformed MIME that cannot be indexed; object missing or integrity failure.

## Requirements

### Functional Requirements — directory

- **008-FR-001**: The system MUST model mail principals (users), user and shared mailboxes, aliases (1–100 mailbox targets) and at most one catch-all per domain. All belong to one tenant.
- **008-FR-002**: An address MUST be unique across mailboxes and aliases, lowercase ASCII, compared case-insensitively. Proposed default (review): `local+tag` resolves to `local` when no exact address exists.
- **008-FR-003**: Aliases and catch-all MUST target mailboxes of the same tenant only; no external forwarding and no alias chains.
- **008-FR-004**: `IRecipientDirectory` MUST resolve an address to `Accepted(tenant, mailbox targets)` or a rejection `NotHosted`, `Unknown`, `Disabled`, `OverQuota`, `Temporary`. Resolution order: exact mailbox, exact alias, plus-tag base, catch-all.
- **008-FR-005**: `postmaster` and `abuse` MUST resolve for every active inbound domain; activation requires a configured target. They cannot be removed while inbound is active.
- **008-FR-006**: Proposed default (review): a deleted address cannot be reassigned for 30 days without an explicit administrator override; reassignment never exposes prior content.
- **008-FR-007**: Proposed default (review): at most 10,000 mailboxes and 10,000 aliases per tenant.

### Functional Requirements — inbound domain onboarding

- **008-FR-008**: Inbound MUST be a separate, explicit activation of a claimed, verified, enabled domain with states `disabled`, `pending-mx`, `active`. Activation verifies that MX records point only to the configured `MailPlatform:MxHostName`, and warns before replacing other MX.
- **008-FR-009**: MX instructions, verification, drift and authorized publication use the 005 desired record set; this feature only supplies the inbound state through `IDomainMailCapabilities` and requires explicit confirmation before activation.
- **008-FR-010**: Inbound acceptance uses its own last-successful-proof timestamp. Proposed default (review): 72 hours grace after the last successful ownership proof; then temporary refusal. Disabled or released domains are refused permanently.
- **008-FR-011**: A domain with mailboxes or aliases MUST NOT be released.

### Functional Requirements — store and identifiers

- **008-FR-012**: The mailbox store MUST provide atomic deliver, append, list, fetch metadata, set flags, copy, move, expunge, folder management and changes-since, for both IMAP and API use.
- **008-FR-013**: Each folder MUST have a nonzero 32-bit UIDVALIDITY that never decreases for a recreated name, a UIDNEXT, and UIDs strictly ascending and never reused.
- **008-FR-014**: Each mailbox MUST keep a 63-bit MODSEQ allocated under a lock held to commit, so that a reader never later observes a lower value. Expunge tombstones are kept 30 days (Proposed default (review)); older sync requests require full resynchronization.
- **008-FR-015**: New mailboxes MUST have `INBOX`, `Drafts`, `Sent`, `Trash`, `Junk`, `Archive` with RFC 6154 special-use. Proposed default (review): delimiter `/`, depth 10, 255 octets per name, 500 folders; names stored as NFC UTF-8.
- **008-FR-016**: Messages support `\Seen`, `\Answered`, `\Flagged`, `\Deleted`, `\Draft` and up to 32 keywords of 64 ASCII characters. In shared mailboxes flags, including `\Seen`, are shared (Proposed default (review)). The store MUST support claiming `\Recent` for IMAP4rev1.
- **008-FR-017**: Envelope, structure, header block (bounded at 64 KiB) and size MUST be stored in PostgreSQL so that listing and header fetches do not read object storage.
- **008-FR-018**: Content MUST be immutable, encrypted and verified by length and SHA-256 through `IContentStore`, with the database row (holding the `ContentReference` envelope) created before the object and the object deleted before the row. Copy and multi-recipient delivery share one object.
- **008-FR-019**: The tenant scan policy (owned by 001) applies to the **whole** mailbox message, not only attachments, however it enters: inbound delivery (004), append, draft, import, API send and submission (009). Under `required`, unavailable → retryable refusal, infected → permanent refusal. This requires 001 to expose its policy as a tenant-wide scan policy (its "attachments only" scope covers only its own REST send API), readable by the mail capabilities. clamd `StreamMaxLength` and `MaxFileSize` MUST be at least 80M (as in 001).

### Functional Requirements — quota, search, rules

- **008-FR-020**: Quota limits logical bytes and message count per mailbox, counting every folder entry. Proposed default (review): 10 GiB and 1,000,000 messages; tenant default and per-mailbox override within platform bounds.
- **008-FR-021**: Search MUST support flags, UID sets, dates, size, header fields and case-insensitive substring over addresses, subject and body text, scoped to one authorized mailbox.
- **008-FR-022**: Proposed default (review): full-text stance is PostgreSQL with `pg_trgm` over extracted text (decoded text parts, HTML reduced to text), bounded to 256 KiB per message, for IMAP substring semantics. Attachment contents, stemming and ranking are not provided. The index is sensitive data and is purged with the message. A tenant may disable body indexing; body search then matches nothing and this is documented.
- **008-FR-023**: Rules are a bounded Sieve-like list per mailbox (50 rules, 10 conditions): conditions on headers, addresses, subject, size; actions move, flag, mark read, discard to Trash, stop. No forward, redirect, auto-reply or reject. RFC 5228/ManageSieve are not provided. Rules do not move mail out of Junk or quarantine.

### Functional Requirements — sharing, API, sending

- **008-FR-024**: Access is deny by default. Grants on a mailbox are `read`, `write` (implies read), `send-as`. The owner of a user mailbox has all three. Revocation applies to the next operation.
- **008-FR-025**: Tenant administrators manage addresses, grants and quotas but MUST NOT read mail content through the admin API or portal (Proposed default (review)). An administrator may create an app password for a mail user (009-FR-003), which gives access to that user's mail from a mail program; the user is told in their mailbox (009-FR-032, OQ-031 decided 2026-12-25).
- **008-FR-026**: The REST API under `/api/mail/v1` MUST provide mailboxes, folders, message pages (stable cursors), metadata, raw MIME, part download, flags, move, copy, delete, search, changes-since and send, authenticated by tenant OIDC token or an app password with `rest` scope (both from 009). Tenant API keys give no mailbox access.
- **008-FR-027**: Downloads MUST use `Content-Disposition: attachment`, `nosniff` and a safe filename; HTML is data and is never rendered by server or portal.
- **008-FR-028**: Mailbox sending MUST go through the existing outbox as a distinct principal (mailbox user), never by borrowing an API key. It requires a managed sender identity for the address on a domain with active DKIM, and re-checks all authorization at the handoff fence.
- **008-FR-029**: The outbox MUST accept a validated submitted MIME message held by reference, with a separate envelope. Exactly one `From` equal to an authorized address; `Bcc`, `Return-Path`, `Received`, `Authentication-Results`, `DKIM-Signature`, `ARC-*`, `Resent-*` removed; `Date`/`Message-ID` added when absent; a `Message-ID` of the platform's own form, or with encoded words, replaced (002-FR-052); `Sender` refused unless equal to `From`.
- **008-FR-030**: Suppression, bounce hold, tenant and per-mailbox rate limits MUST apply. Proposed default (review): 20 envelope recipients per message (the outbox limit kept by 001), 30 messages per minute and 1,000 recipients per day per principal.
- **008-FR-031**: API send takes either text/HTML fields or an existing draft (draft creation accepts bounded `message/rfc822`, so attachments do not depend on the API-key-bound uploads of 001). API send saves to `Sent`; SMTP submission does not (the client appends it).
- **008-FR-032**: A permanent failure of a mailbox-originated message, read from the 003 event records, MUST create a locally generated delivery notice in the originating Inbox without sending external mail.

### Functional Requirements — retention, security, admin

- **008-FR-033**: Proposed default (review): Trash and Junk are purged after 30 days; general age-based retention is off by default and configurable per tenant and mailbox; deleted mailboxes are recoverable for 30 days; unreferenced objects are deleted after at least 7 days. A per-mailbox hold flag stops all purging.
- **008-FR-034**: All tables MUST have row-level security by tenant, and content tables additionally by mailbox. Each capability uses a distinct non-owner role.
- **008-FR-035**: Admin changes to addresses, grants, quotas, retention and inbound state MUST be audited transactionally, CSRF protected and available in the portal in EN and IT.
- **008-FR-036**: Logs, telemetry and events MUST NOT contain addresses, subjects, search terms or content.

### Key Entities

- **Mail principal**: A tenant user who can own mailboxes and hold credentials (009).
- **Mailbox**: Address, kind (`user`, `shared`), quota, retention, MODSEQ counter.
- **Alias / catch-all**: Routing only; no storage.
- **Folder**: Name, special use, UIDVALIDITY, UIDNEXT.
- **Message entry**: Folder, UID, MODSEQ, flags, keywords, internal date, metadata, content reference.
- **Mail content**: Immutable object reference with length and digest; referenced by entries, quarantine and outbox.
- **Grant**, **rule**, **tombstone**, **inbound domain state**.

## Success Criteria

- **008-SC-001**: Identifier and quota invariants hold under concurrent randomized operations across two processes.
- **008-SC-002**: Every table and endpoint has a passing cross-tenant and cross-mailbox denial test.
- **008-SC-003**: Listing 100 messages of a 100,000-message folder reads no object and meets a measured latency recorded in evidence.
- **008-SC-004**: No object is deleted while referenced, in fault-injection tests.
- **008-SC-005**: Existing API-key email sending remains unchanged and green.

## Assumptions and Boundaries

- Depends on: `IContentStore`, `IContentScanner`, scan policy, large-message dispatch (001); delivery units and functions (002); event records (003); DNS record set and `IDnsLookup` (005); mail authentication (009) for the REST API.
- Mailbox and inbound events are not in the 003 catalog; this feature adds no webhook types.
- Out of scope: webmail UI, calendars and contacts, ManageSieve, external forwarding, vacation replies, legal e-discovery export, mailbox import/migration.

## Existing Behavior and Gap

- There are no mailboxes. `src/backend/Domains/Email/SenderIdentity.cs` gives conservative address normalization (ASCII, local part case preserved), which the directory must fold for matching.
- `email_domains` (`AdministrationMigration009.cs` and later) provides tenant ownership proof; no inbound state. See `docs/email-domains.md`.
- Tenant isolation uses `rystem.tenant_id` (`Infrastructures/Administration/TenantDatabase.cs`) and guarded roles (`RuntimeDatabaseGuard.cs`, `docs/database-runtime.md`).
- Today the outbox is bound to an API key (`email_outbox.key_id NOT NULL`, `AdministrationMigration027.cs`; `ApiKeySendFence`), allows 20 recipients and composes its own MIME (`MimeKitEmailComposer.cs`); `OutboundEmail` is limited to 128 KiB, `MailKitEmailTransport.MatchesEnvelope` accepts one text part, and `DkimMimeSigner` refuses `Bcc`, `Received` and similar headers. 001 and 002 change several of these (streaming, attachments, delivery units); sending as a mailbox must build on their result.
- `IArtifactStore` has no delete and an 8 MiB bound; it is not the mail content store.

## Verification

`Domains.Tests/Mail`, `Applications.Tests/Mail` against PostgreSQL, Playwright `src/frontend/tests/mail-*.spec.ts`, and external acceptance. See [plan.md](plan.md), [tasks.md](tasks.md), ADR 0252.
