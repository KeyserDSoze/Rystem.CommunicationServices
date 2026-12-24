# Product specifications

This index follows the spec-driven structure used by the Poste reference repository, adapted to Rystem's .NET modular-monolith architecture and OpenCode workflow. The reference's Codex-specific integration is intentionally not copied.

Specs describe expected behavior. `evidenze.md` records observed verification; a spec or a green unit test alone does not establish production readiness.

## Current feature specifications

| Specification | Scope | Status |
|---|---|---|
| [001 · Outbound HTML and attachments](001-outbound-content/spec.md) | Extend the existing send contract and durable outbox to support HTML and attachments without weakening idempotency, privacy or retention. | HTML slice implemented and locally verified; attachment design decisions open; not production-ready |

## Target capability breakdown

The complete product target is recorded in [functional-analysis.md](../docs/functional-analysis.md). The following feature specs are to be detailed before their implementation slices:

| Planned feature | Target capability | Current baseline |
|---|---|---|
| 002 · Tenant-selected delivery | Authenticated relay or direct-MX adapter selected per tenant. | Configured authenticated TLS relay; Postfix is an acceptance lab. |
| 003 · Delivery webhooks | Signed, retried and deduplicable delivery/bounce notifications alongside polling. | Polling and trusted private DSN feedback; no customer webhook delivery. |
| 004 · Inbound mailboxes | Inbound SMTP routing, mailbox lifecycle/storage, IMAP and API, OIDC/OAuth2 and service-managed credentials. | No general inbound MTA or mailbox/IMAP; DSN intake is a private feedback channel. |
| 005 · Tenant DNS provisioning | Manual instructions/verification and explicitly authorized provider integrations. | DNS ownership proof and diagnostics; no tenant DNS writes. |
| 006 · TLS/ACME lifecycle | Operator-provided and automated certificates for edge and MTA, including renewal and activation. | TLS configuration and staging helpers; no complete automated lifecycle. |
| 007 · Deployment expansion | Docker/on-premises and Kubernetes first, then Azure, AWS and Google Cloud. | Docker packaging and Azure foundation; other targets require phased implementation and evidence. |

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
