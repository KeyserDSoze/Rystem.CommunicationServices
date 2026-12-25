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

## MVP and delivery order

Amended 2026-12-24 by the product owner, and on 2026-12-25 by ADR 0267, which adds the full mail server to the first release and changes the order. This replaces "Docker/on-premises and Kubernetes first" in ADR 0250.

The first release (MVP) is: the administrative portal for domains, DNS, senders, templates and configuration; the REST send API; relay and direct-MX delivery, both, selected per tenant; bounce reception only for inbound mail; installation on Azure. It must be secure and authenticate as legitimate mail (SPF, DKIM, DMARC, aligned return path, TLS). Attachments, mailboxes, IMAP, submission, webhooks, the client SDK, Kubernetes, AWS and Google Cloud follow. Docker Compose remains the development and test environment.

Order, by spec phases marked MVP: 001 send contract (HTML, Cc, Bcc, Reply-To, display name, OpenAPI), 012 portal security and onboarding, 005 DNS with Azure DNS, 002 transports and delivery with 003 event polling, 011 templates, 004 bounce listener, 006 certificates, 007 Azure.

Azure limits outbound TCP 25 to some subscription types. Where it is blocked, the delivery role runs on a host outside Azure, or the tenant uses a relay. The portal must check this before enabling direct delivery.

## Later contracts

Added while specifying: `IDnsLookup` and `IDnsZoneResolver` (005), `IFeedbackReportHandler` and `IDeliveryTransport` (002, used by 004), `IMailEventReader` (003). `plan.md` of the owning spec is the reference for signatures.

## Consequences

- Object storage and horizontal scaling are possible for mailboxes.
- The project owns protocol security, client compatibility and abuse resistance on ports exposed to the Internet. Parsers must be bounded, tested against malformed input and verified against independent clients and servers before any listener is exposed.
- Passing local tests does not establish deliverability, client compatibility or production readiness.
- Database migrations take the next free number when implemented; specifications do not reserve numbers.
