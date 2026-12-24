# Implementation Plan: Tenant mailboxes

**Branch**: `main` | **Feature Directory**: `specs/008-mailboxes` | **Date**: 2026-12-24 | **Spec**: [spec.md](./spec.md)

## Summary

Not part of the MVP. Add the mail directory and mailbox store (PostgreSQL metadata, encrypted objects), inbound domain onboarding, admin API and portal, mailbox REST API, sending through the existing outbox, and retention.

## Technical Context

**Language/Version**: .NET 11; TypeScript for the portal
**Primary Dependencies**: ASP.NET Core, Npgsql, MimeKit; PostgreSQL 17 with `pg_trgm`
**Storage**: PostgreSQL state and search text; `IContentStore` for bytes
**Testing**: xUnit domain and PostgreSQL integration (`TEST_POSTGRES`), Playwright
**Target Platform**: Linux containers; Docker/on-premises first. Managed PostgreSQL must permit `pg_trgm`
**Project Type**: Modular monolith; web API, `MailHost` consumers, maintenance worker
**Performance/Scale**: NEEDS CLARIFICATION (OQ-012)
**Constraints**: Tenant and mailbox isolation; no content in logs; schema migrations take the next free number

## Constitution Check

- [x] Contracts in `Business/Mail`; pure rules in `Domains/Mail`.
- [x] TDD with concurrency and isolation integration tests.
- [x] Deny by default grants; RLS by tenant and mailbox.
- [x] Retention, deletion, search-index sensitivity and scan policy defined.
- [x] Outbox uncertain-handoff semantics preserved.
- [x] ADR for the mailbox schema and mailbox sending is a task.

## Design and Research

### Contracts (owned here)

```text
IRecipientDirectory                      (consumed by 004, 009)
  ResolveAsync(address) -> RecipientResolution { Accepted(tenantId, targets) | NotHosted | Unknown | Disabled | OverQuota | Temporary }

IMailboxStore  — the mailbox store contract   (consumed by 004, 009, REST)
  DeliverAsync(InboundDelivery)          several mailboxes, rules, Junk placement, one transaction
  ListFolders / Create / Rename / Delete / Subscribe
  OpenFolder(claimRecent) -> FolderSnapshot(uidValidity, uidNext, highestModSeq, counts)
  ListEntries(uidSet, changedSince) / GetStructure / OpenContent(range)
  Append / SetFlags(unchangedSince) / Copy / Move / Expunge(uidSet) / Search
  ChangesSince(modSeq) -> changes + vanished UIDs
  GetQuota

IMailAccess            principal -> accessible mailboxes and rights   (consumed by 009, REST)
IMailboxSubmission     principal + envelope + content reference -> outbox   (consumed by REST, 009)
IMailboxChangeFeed     LISTEN/NOTIFY with polling fallback; payload = mailbox id and MODSEQ only
```

Every store call carries a `MailAccessContext(tenantId, principalId, mailboxId)` built by trusted code after authorization.

### Schema (logical)

`mail_principals`, `mail_addresses` (global unique normalized address → mailbox or alias), `mail_mailboxes`, `mail_alias_targets`, `mail_catch_all`, `mail_grants`, `mail_folders`, `mail_entries`, `mail_tombstones`, `mail_content`, `mail_search_text`, `mail_rules`, `mail_inbound_domains`, `mail_audit`. Composite `(tenant_id, …)` keys and foreign keys, `ENABLE ROW LEVEL SECURITY` with `USING` and `WITH CHECK` on `rystem.tenant_id`, plus `rystem.mailbox_ids` on folder, entry, tombstone, search and rule tables. Both are transaction-local settings, as in `TenantDatabase.OpenAsync`.

### Database capabilities

| Connection | Used by | Rights |
|---|---|---|
| `PostgresTenant` (existing) | Admin API | Directory, grants, quotas, inbound state, audit; no content tables |
| `PostgresMailAccess` | REST API, `imap` role | DML on folder/entry/search/rule tables under RLS |
| `PostgresMx` (004) | `mx` role | EXECUTE resolve and deliver only |
| `PostgresMailSubmit` | REST send, `submission` role | EXECUTE mailbox enqueue only |
| `PostgresMailMaintenance` | maintenance worker | EXECUTE bounded purge and orphan functions |

The 002 `rystem_delivery_claim/begin/complete` functions gain a principal-kind branch in the current-authorization check; no second delivery path. `RuntimeDatabaseGuard`, `RestoredDatabaseVerification`, `RuntimeProfiles` and `docs/database-runtime.md` change with each migration.

### Identifiers

UIDVALIDITY from one non-cycling database sequence bounded to 32 bits. UID from `mail_folders.uid_next` and MODSEQ from `mail_mailboxes.modseq`, both allocated by row update inside the writing transaction; lock order tenant → mailbox → folder to avoid deadlock. Move across folders creates a new UID and a tombstone atomically.

### Sending

Additive migration on top of the 001/002 schema: `email_outbox.principal_kind` (`api_key` | `mailbox`), nullable `key_id`, `mail_principal_id`, `mailbox_id`, `content_kind` (`composed` | `submitted_mime`), `content_id`. Envelope recipients stay in `recipients`, as in 001. Check constraints keep existing rows valid. A new enqueue function and a current-authorization function for mailbox principals; idempotency unique on `(tenant_id, principal, idempotency_key)`; SMTP submissions get a server-generated key. Signing, streaming, leases and temporary dispatch files follow 001-FR-014–016; delivery units and return path follow 002. Submitted MIME is bounded by the 001 composed MIME ceiling (72 MiB).

### Rejected alternatives

- Maildir or filesystem storage: not stateless.
- Full message bytes in PostgreSQL: contradicts ADR 0252.
- External search engine: extra stateful system; revisit on measured need.
- Reusing API keys for users: breaks audit and authorization.

### Shared contracts consumed

`IDomainMailCapabilities` (005) is implemented here for inbound; 009 adds submission, IMAP and autodiscovery. MX checks use 005 verification and `IDnsLookup`.

## Cross-feature phase order

See [004 plan](../004-inbound-smtp/plan.md#cross-feature-phase-order). The whole feature follows the MVP. Summary: P1 first; P2–P4 before 004 delivery (004-P3) and 009 authentication; P6 after 009-P1; P7 after 002 and before 009-P5; P8 before production `Full` mode MX (the bounce-only listener is exempt and needs nothing from this feature, 004-FR-042).

## Project Structure

```text
src/backend/Domains/Mail/Mailboxes/
src/backend/Business/Mail/Mailboxes/
src/backend/Infrastructures/Mail/
src/backend/Infrastructures/Administration/AdministrationMigration<next>.cs
src/backend/Applications/Mail/{MailAdminEndpoints.cs,MailboxApiEndpoints.cs,MailMaintenanceHostedService.cs}
src/frontend/{MailDomainPanel.tsx,MailboxPanel.tsx,AliasPanel.tsx}
tests/backend/Domains.Tests/Mail/
tests/backend/Applications.Tests/Mail/
src/frontend/tests/
```

**Structure Decision**: As above.

## Risks and Rollback

- Outbox schema and function changes affect live sending: additive columns, both principal kinds tested from empty and upgraded databases, re-grant instructions for replaced functions.
- Database and object storage backups can diverge: deletion grace of at least 7 days and a reconciliation report; restore order documented.
- Search text and header blocks are sensitive plaintext in PostgreSQL: encrypted volumes and backups are required.
- Onboarding MX moves real mail: explicit confirmation; rollback instruction shows previous MX.
- Capabilities are flag gated (`Mail:Enabled`, `Mail:ApiEnabled`, `Mail:SendingEnabled`), default off.

## Complexity Tracking

| Exception | Reason | Simpler alternative rejected because |
|---|---|---|
| Mailbox-level RLS | Defense in depth between users of a tenant | Tenant-only RLS lets one query bug expose another user's mail |
| Second outbox principal | Users are not API keys | Synthetic keys would weaken authorization and audit |
