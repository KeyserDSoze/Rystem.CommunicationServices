# ADR 0250 — Expanded multi-tenant email platform scope

Status: accepted product direction; architecture and deployment details remain incremental decisions. Deployment order and mail-server implementation amended by ADR 0252 (Azure first; in-house servers).

The product target includes outbound and inbound email for multiple tenants. Outbound supports an authenticated SMTP relay and direct-MX delivery selected per tenant, HTML and attachments, polling and customer webhooks for delivery/bounce outcomes. Inbound mail is routed to tenant mailboxes and is available by IMAP and an API, with OIDC/OAuth2 and service-managed mailbox authentication. Tenant DNS supports manual guidance/verification and explicitly authorized provider automation. Service edge and MTA TLS support operator-provided certificates and an automated ACME lifecycle. Deployment targets are phased: Docker/on-premises and Kubernetes first, followed by Azure, AWS and Google Cloud.

The REST API and client SDKs are Rystem contracts; ACS wire/API compatibility is not required. DKIM signing keys remain separate from X.509 TLS certificates. Existing tenant isolation, verified sender authorization, durable idempotency, payload minimization and explicit uncertain SMTP outcomes remain invariants.

This product-scope decision supersedes the first-release exclusion of inbound mailbox/IMAP in ADR 0001. It does not choose MTA/IMAP implementations, mailbox schema, DNS providers, attachment limits/scanning/storage, IP/reputation policy, webhook delivery guarantees, ACME provider, cloud topology or service objectives. Those choices require feature specifications, open-question resolution, focused ADRs and test/operational evidence before implementation or production enablement.

Delivery is incremental; a capability is not considered implemented because it appears in the target scope. Current implementation and gaps are tracked in `specs/README.md` and `specs/riferimenti/funzionali.md`.
