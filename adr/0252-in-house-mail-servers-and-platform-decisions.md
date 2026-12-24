# ADR 0252 — In-house mail protocol servers and platform decisions

Status: accepted by the product owner, 2026-12-24. Supersedes in ADR 0001 the sentence "No custom SMTP protocol implementation" and the optional Postfix adapter for direct-MX delivery. Complements ADR 0250.

## Context

Dovecot Community Edition has no object storage mailbox driver and, from 2.4, no built-in replication or director. Stalwart is recent (1.0 in October 2026) and keeps per-tenant isolation and per-domain directories in its commercial edition. Writing the servers was evaluated as the largest and riskiest option; the product owner chose it knowingly.

## Decisions

1. **Protocol servers are written in-house in .NET**: inbound SMTP (MX), SMTP submission, IMAP and direct-MX delivery. MimeKit/MailKit (MIME and client-side SMTP/IMAP), .NET TLS and cryptography, and cloud SDKs remain allowed dependencies. Postfix is used only as an interoperability peer in test labs.
2. **Storage**: message and attachment bytes go to object storage, encrypted before upload; PostgreSQL holds metadata, state and references. There is no durable local queue: any node can be replaced.
3. **Malware scanning**: ClamAV behind a port. Tenant policy is `off` or `required`. When required and the scanner is unavailable, the operation is refused as retryable (HTTP 503, SMTP 451). Unscanned content is never accepted or dispatched under `required`.
4. **Attachment limits**: platform ceiling of 50 MB of decoded attachment bytes and 20 attachments per message; tenants may set lower limits. The resulting MIME can approach 70 MB and many remote systems reject it.
5. **Transport**: each tenant selects relay or direct-MX. No implicit fallback.
6. **DNS**: manual instructions plus integrations for Cloudflare, Azure DNS, AWS Route 53 and Google Cloud DNS.
7. **Mailboxes**: mailboxes, aliases, shared mailboxes, catch-all, folders, quota, search and retention. Users authenticate with tenant OIDC (`OAUTHBEARER`/`XOAUTH2`) or service-managed application passwords.

## Topology

- The web application container (UI and API, ADR 0001) is unchanged.
- A new host, `src/backend/MailHost`, runs with one explicit role per process: `mx`, `submission`, `imap` or `delivery`. Roles run as separate containers and scale independently.
- Nodes are stateless. SMTP replies with success to `DATA` only after content is durably stored and the database transaction committed. IMAP state (`UIDVALIDITY`, UID, `MODSEQ`, flags) lives in PostgreSQL; change notification uses `LISTEN/NOTIFY` with a polling fallback.
- Every role uses its own restricted database capability, as existing workers do.
- Every new listener and capability is disabled by default and requires explicit configuration.

## Layering

Pure grammar, address and policy rules go to `Domains/Mail`; use cases and ports to `Business/Mail`; PostgreSQL, object storage, scanner, DNS and certificate adapters to `Infrastructures`; protocol sessions and composition to `MailHost`.

## Shared contracts

Specifications must reuse these names and owners instead of defining parallel ones.

| Contract | Owner spec | Consumers | Purpose |
|---|---|---|---|
| `IContentStore` | 001 | 004, 008, 009 | Streaming put/get/delete of tenant-scoped encrypted content with length and SHA-256 verification. `IArtifactStore` (ADR 0143) stays for its current use. |
| `IContentScanner` | 001 | 004, 008, 009 | ClamAV scan with `Clean`, `Infected`, `Unavailable` outcomes. |
| `ITransportSelector` | 002 | 003 | Tenant choice of relay or direct delivery. |
| Mail event outbox | 003 | 002, 004, 008 | Transactional events that feed polling and webhooks. |
| `IDnsZoneProvider` | 005 | 006 | Bounded record changes in a zone the tenant or operator authorized. |
| Certificate source | 006 | 004, 009 | Current certificate by host name (SNI), reloadable without restart. |
| `IRecipientDirectory` | 008 | 004, 009 | Resolve a recipient address to mailboxes, aliases or rejection. |
| Mailbox store | 008 | 004, 009 | Append, list, flag, move and expunge with IMAP-compatible identifiers. |

## Delivery order

001 attachments, 002 direct delivery, 003 events and webhooks, 005 DNS, 006 TLS/ACME, 004 inbound SMTP, 008 mailboxes, 009 IMAP, submission and authentication, 010 .NET client SDK, 007 deployment targets. Container packaging grows with each feature; 007 covers the platform targets.

## Consequences

- Object storage and horizontal scaling are possible for mailboxes.
- The project owns protocol security, client compatibility and abuse resistance on ports exposed to the Internet. Parsers must be bounded, tested against malformed input and verified against independent clients and servers before any listener is exposed.
- Passing local tests does not establish deliverability, client compatibility or production readiness.
- Database migrations take the next free number when implemented; specifications do not reserve numbers.
