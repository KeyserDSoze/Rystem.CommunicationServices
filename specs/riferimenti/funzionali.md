# Functional source and state matrix

This matrix separates user-approved product scope from repository behavior. “Existing” means observed in repository code or documentation, not production acceptance.

| ID | Functional target | Decision/source | Existing state | Gap or next verification |
|---|---|---|---|---|
| FP-01 | Independent multi-tenant REST email API, without ACS protocol compatibility. | User-approved scope; `docs/public-email-api.md` | Opt-in send and status API with bearer keys, idempotency and tenant-scoped persistence; text and HTML alternatives are accepted. | Keep admission/security invariants and verify deployment readiness. |
| FP-02 | Plain-text and HTML messages, plus attachments. | User-approved scope; ADR 0251 and `docs/functional-analysis.md` | Text-only and HTML-only/combined submissions persist and compose; attachments remain unimplemented. | Resolve staged-upload, bounds, storage, scanning and lifecycle decisions before attachment work. |
| FP-03 | Authenticated SMTP relay and direct-MX delivery selected per tenant. | User-approved scope; ADR 0001 | Configured MailKit TLS relay; Postfix acceptance labs. | Tenant configuration, direct-MX production topology and real transport evidence. |
| FP-04 | Polling and webhooks for delivery and bounce outcomes. | User-approved scope | Polling with recipient outcomes and events, and signed webhooks (003). | Acceptance with a public receiver from the target environment. |
| FP-05 | Inbound email routed to tenant mailboxes, available via IMAP and API. | User-approved scope; supersedes the first-release exclusion in ADR 0001 | No general inbound SMTP/MTA, mailbox store, IMAP or mailbox API. | Define mailbox model, abuse controls, storage, retention, auth and protocol boundaries. |
| FP-06 | Mailbox users authenticate using OIDC/OAuth2 and service-managed credentials. | User-approved scope | No mailbox users or authentication. | Account linking, scopes, recovery, revocation and client compatibility. |
| FP-07 | TLS certificates are operator-provided or automatically managed through ACME for edge and MTA. | User-approved scope | Backend TLS and offline staging/renewal helpers. | Automated issuance, scheduling, activation, monitoring and rollback. DKIM remains separate. |
| FP-08 | Tenant mail DNS is managed manually or by explicitly authorized provider integrations. | User-approved scope | Ownership proof, record guidance and DNS diagnostics. | Provider integrations, consent, scoped credentials, change/rollback and verification. |
| FP-09 | Docker/on-premises and Kubernetes first; Azure, AWS and Google Cloud in phases. | User-approved scope | Docker packaging and Azure Terraform/runtime foundation. | Define per-phase platform acceptance and gather real deployment evidence. |

## Existing contracts to preserve

- Tenant scope comes from authenticated identity; sender/domain authorization is checked at submission and durable handoff.
- API acceptance is not SMTP acceptance, and SMTP acceptance is not recipient delivery.
- Idempotency is scoped, durable, atomic and payload-sensitive; exact retry returns the prior ID, changed content conflicts.
- The outbox payload is subject to bounded retention; payload purge and idempotency horizon are defined by ADR 0047.
- MIME signing keys (DKIM) are distinct from service TLS certificates.
- Existing status and telemetry do not include message bodies or attachment bytes.
