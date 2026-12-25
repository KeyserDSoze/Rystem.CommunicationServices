# ADR 0270 — Mailboxes and Full inbound mail

Status: accepted for specification 008 phases 1 to 4 (with search and retention from phases 5 and 8), the content store and scanner of specification 001, and `Full` mode of specification 004 (schema 63). Follows ADR 0252 and ADR 0269. Records decisions of 008 T003; the Proposed defaults of 001, 004 and 008 still need the owner's confirmation.

## Context

The platform could send and could receive delivery reports. It had no mailboxes: nothing to deliver mail to, nothing to keep it in, and nothing for IMAP or submission (009) to read.

## Decision

**Content is encrypted before it leaves the process.** `IContentStore` gives each object a random data key, AES-256-GCM over 64 KiB chunks that authenticate object, position and last chunk, and wraps the data key with an operator key named in a 256-byte envelope kept in PostgreSQL. Backends only see ciphertext under `content/v1/{tenant}/{content}`: a private folder (`Local`, refused in production unless explicitly allowed) or an Azure Blob container through a managed identity, create-only. A row exists before its object and the object is deleted before the row, so the store is never listed. S3 is not built.

**Scanner unavailable means "try again".** `IContentScanner` speaks `zINSTREAM` to clamd. Only `OK` is clean and only `FOUND` is infected; size limits, errors, silence and no configured scanner are `Unavailable`, which under the organization's `required` policy (the default) is `451` for SMTP and a refusal for the store. The policy covers the whole message.

**The database keeps the rules.** Every mail table has row security by organization; folders, entries, search text and tombstones also by mailbox. Addresses are one table, so a mailbox and an alias can never share one. Counters, default folders, the release guard and the proof timestamp are triggers. The store checks the principal's rights inside every transaction, then locks organization, mailbox, folder and content in that order.

**IMAP-compatible identifiers now, no IMAP yet.** UIDVALIDITY comes from a sequence, UIDs only grow, every change takes the next MODSEQ of its mailbox under the mailbox row lock held to commit, expunge leaves a tombstone for 30 days, and `LISTEN/NOTIFY` with a 5-second poll wakes readers. Only identifiers travel in notifications.

**Separate roles.** The administration (`rystem_tenant`) manages the directory and sees counts through one function; it has no grant on folders, entries, search text or content. The mailbox store (`rystem_mail_access`) and maintenance (`rystem_mail_maintenance`) are new roles. The listener keeps reading no table: `Full` mode adds four functions in an optional grant file, and a role with more or less stops the process.

**The listener decides inside the session.** `MailboxMailHandler` asks the report handler first, then the recipient directory (exact address, alias, `+` base, catch-all; `postmaster` and `abuse` fall back to the domain's postmaster mailbox). One organization and no mixing of reports and mailboxes per message. After `DATA`: loops, sender checks (SPF, DKIM, DMARC), scan, score, content reservation with the organization's rate limit, encrypted write, then one transaction that resolves the recipients again and files the message in every mailbox. `250` only after that commit. No bounce, forward or automatic reply is ever generated.

**Sender checks, with limits.** SPF per RFC 7208 with its lookup limits; DKIM with MimeKit, at most five signatures, no `rsa-sha1`, and signatures that cover only part of the body (`l=`) do not count; DMARC with the organizational domain of the pinned PSL. A DNS failure that could change a refusal is `451`. A refusal asked by the sender domain (`p=reject`) is honoured unless the organization chose Junk instead.

**Abuse: a score, not a filter.** A fixed, explainable sum (authentication, block list, greeting, reverse DNS, attached programs, the organization's allow and block lists) sends to Junk from 5.0 and refuses from 15.0. Allow lists only count for authenticated names. There is no quarantine: what 004 would quarantine (10.0) goes to Junk. No greylisting and no ARC yet.

**Parsing is bounded first.** A scan of the raw bytes limits MIME parts, boundaries and header sizes before MimeKit sees them (ADR 0269 found gigabyte allocations). A message beyond the limits is delivered opaque: top headers only, no body index, DKIM unverified.

**Receiving is explicit.** A verified domain is turned on with a mailbox for `postmaster`, is `pending_mx` until its MX records name only `MailPlatform:MxHostName`, then `active`. Mail is still accepted for 72 hours after the last successful ownership proof, then deferred. A domain with mailboxes or aliases cannot be released. A deleted address stays reserved for 30 days unless the administrator says otherwise.

**Portal: administration only.** Five sections under "Email receiving" in English and Italian. Administrators see addresses, access, limits, counts and a delivery log with time, size and check results; never senders, subjects or bodies. Mail users cannot sign in: that comes with 009.

## Consequences

Schema 63 needs the `pg_trgm` extension for substring search (search works without the index where it cannot be created) and two new database roles. Deployments without mailboxes change nothing else: every capability is off by default.

Local content storage ties a deployment to one server and one backed-up volume. Losing the encryption keys loses all mail.

Readiness of a `Full` listener checks the database, not the scanner or its limits (004-FR-024 asks for both): a wrong clamd configuration is found only in its documentation and in `451` replies.

Not built, and required before later phases are complete: mailbox REST API (008-P6), sending as a mailbox (008-P7), delivery rules, body-index opt-out, restoring a deleted mailbox, quarantine, greylisting, ARC and trusted sealers, S3 content backend, attachments on the send API (001), Azure packaging, load measurements, independent security review and every external acceptance.
