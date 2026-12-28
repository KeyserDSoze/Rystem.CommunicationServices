# Product specifications

This index follows the spec-driven structure used by the Poste reference repository, adapted to Rystem's .NET modular-monolith architecture and OpenCode workflow. The reference's Codex-specific integration is intentionally not copied.

Specs describe expected behavior. `evidenze.md` records observed verification; a spec or a green unit test alone does not establish production readiness.

## Feature specifications

The first release (MVP) is defined in [ADR 0252](../adr/0252-in-house-mail-servers-and-platform-decisions.md): administrative portal, send API with templates, relay and direct-MX delivery, bounce reception, on Azure. [ADR 0267](../adr/0267-full-mail-server-before-the-remaining-relay-work.md) adds the full mail server: inbound SMTP, mailboxes, IMAP and submission. Each spec marks its MVP phases.

| Specification | Scope | In the MVP | Status |
|---|---|---|---|
| [001 · Outbound content](001-outbound-content/spec.md) | HTML, Cc, Bcc, Reply-To, display name, OpenAPI; later attachments. | Yes, except attachments | HTML, addressing and attachments implemented; local evidence only, not enabled anywhere |
| [002 · Tenant delivery](002-tenant-delivery/spec.md) | Relay or direct-MX per tenant, return path, unsubscribe, message list, test send, bounces. | Yes | Relay, direct delivery, bounces, spam complaints, message list and unsubscribe headers implemented; external acceptance not (no real provider report seen) |
| [003 · Events and webhooks](003-events-webhooks/spec.md) | Event outbox and status polling; later signed webhooks. | Events and polling | Events, polling and signed webhooks implemented; verified locally, not against a public receiver |
| [004 · Inbound SMTP](004-inbound-smtp/spec.md) | Bounce listener; later the full mail server. | Yes, full server (ADR 0267) | Specified |
| [005 · DNS provisioning](005-dns-provisioning/spec.md) | Guided setup, verification, one-click apply. | Manual and Azure DNS | Manual setup and Azure DNS apply implemented; not verified against Azure |
| [006 · TLS and ACME](006-tls-acme/spec.md) | Certificates for web and mail hosts. | Key Vault and operator files | Specified |
| [007 · Deployment](007-deployment/spec.md) | Azure, development stack, later Kubernetes and clouds. | Azure | Specified |
| [008 · Mailboxes](008-mailboxes/spec.md) | Mailboxes, aliases, shared, catch-all, folders, quota, search, retention. | Yes (ADR 0267) | Specified |
| [009 · IMAP, submission, authentication](009-imap-submission-auth/spec.md) | Mail client access with OIDC and app passwords. | Yes (ADR 0267) | App passwords, IMAP and submission implemented; OIDC and client discovery not |
| [010 · .NET client SDK](010-client-sdk/spec.md) | Typed client with safe retries, attachments and webhook verification. | No | Implemented as 0.1.0, verified locally; not published, license open |
| [011 · Email templates](011-email-templates/spec.md) | Versioned templates and variables in the send API. | Yes | Specified |
| [012 · Portal security and onboarding](012-portal-security-onboarding/spec.md) | MFA, hardening, first-run guide and real end-to-end tests. | Yes | Specified |
| [013 · Marketplace SaaS](013-marketplace-saas/spec.md) | Selling one installation on the Azure Marketplace through Licensing Hub. | No | First slice implemented; rehearsed locally, not against Microsoft |
| [014 · Organization services](014-organization-services/spec.md) | Separate applications inside one organization, each with its own domains, senders, keys and usage. | No | Implemented; verified locally |
| [015 · Sending limits](015-sending-limits/spec.md) | Recipient allowance per hour and day, warm-up, automatic and manual pause, content filtering of outgoing mail. | No | Implemented; verified locally |

"Specified" means not implemented. The baseline of existing capabilities is in [functional-analysis.md](../docs/functional-analysis.md).

## Source and governance matrices

- [Functional requirements and existing-state comparison](riferimenti/funzionali.md)
- [Open decisions](questioni-aperte.md)
- [Verification evidence and residual checks](evidenze.md)

## Workflow

1. Read the Constitution, the affected spec, ADRs and existing docs.
2. Resolve decisions that block safe implementation; record them in the open-questions matrix.
3. Keep `spec.md`, `plan.md`, `tasks.md`, ADRs, code and docs synchronized.
4. For code, write tests first and observe the expected failure before implementation.
5. Record actual test/deployment evidence before closing tasks. Never infer production readiness from a local lab.

Requirement, story, acceptance and task IDs are prefixed with the feature number (for example `001-FR-001`, `001-US-01`, `001-AC-01`, `T001`).
