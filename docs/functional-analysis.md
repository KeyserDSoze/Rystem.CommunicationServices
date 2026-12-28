# Communication Services — functional scope (working draft)

**Status:** Functional-analysis baseline; feature-specific specifications are tracked in `specs/`. The release plan remains phased and unapproved.

This draft consolidates the product decisions recorded during the initial analysis and compares them with the current repository. It is not a claim of production readiness. Product decisions are distinguished from implementation details and operational evidence.

## 1. Product objective

Build a multi-tenant email communication platform with an API of its own. It should provide outbound email capabilities comparable in purpose to Azure Communication Services, without requiring ACS API or SDK compatibility, and additionally support inbound email and user mailboxes.

The target includes:

- outbound email over an authenticated SMTP relay or direct-to-MX delivery, selected per tenant;
- text and HTML message content, with staged attachment upload, tenant/message-specific limits and tenant-configurable scanning policy;
- polling and webhooks for delivery and bounce outcomes;
- inbound email routed to tenant mailboxes, available through IMAP and an API;
- both OIDC/OAuth2 and service-managed mailbox credentials;
- operator-provided TLS certificates and automated ACME certificate management for the service edge and mail transport;
- tenant DNS managed either by the tenant or through explicitly authorized provider integrations;
- deployment support delivered in phases: Docker/on-premises and Kubernetes first, then Azure, AWS and Google Cloud.

This is a broader product than a send-only email API. In particular, inbound mail and IMAP are new product capabilities, not extensions of the existing DSN intake channel.

## 2. Actors

| Actor | Responsibilities |
|---|---|
| Platform operator | Creates and operates the service, configures shared transport and certificate integrations, and manages platform-level controls. |
| Tenant administrator | Manages tenant domains, sender identities, sending policy, DNS mode, webhook destinations and mailboxes. |
| Sending application | Submits authorized outbound messages, requests status and receives delivery events. |
| Mailbox user or client | Authenticates to a tenant mailbox using IMAP or the mailbox API. |
| External mail system | Sends inbound SMTP or receives outbound SMTP delivery. |
| DNS provider | Publishes tenant email records and, when authorized, ACME DNS-01 challenge records. |

## 3. Functional capabilities

### 3.1 Tenant, domain and sender administration

1. A platform operator provisions an isolated tenant.
2. A tenant administrator registers a domain and proves control using DNS.
3. The service displays the required email DNS records and verifies their observed state. Where a supported DNS provider is configured and authorized, the service may also create or update records.
4. The tenant manages sender identities and grants sending permissions to applications.
5. The tenant can inspect and revoke credentials and identities without exposing stored secrets.

The existing domain ownership proof, sender administration, sender groups and API-key management provide part of this capability. Supported DNS providers and the authorization model for automated tenant DNS changes remain to be defined.

### 3.2 Email authentication and service certificates

- DKIM signing keys are generated, protected, published as DNS TXT records, verified, activated, rotated and revoked.
- SPF and DMARC are surfaced as domain configuration/diagnostics; diagnostics must not be presented as proof that a message will pass recipient authentication.
- TLS certificates protect the HTTPS edge and SMTP service hostnames. The service must accept operator-provided certificates and support an automated ACME lifecycle.
- DKIM keys and X.509 TLS certificates have separate purposes, storage, rotation and recovery procedures.

The current code has DKIM key lifecycle and signing primitives, direct backend TLS configuration, and certificate staging checks. It does not yet provide a complete automated issuance, renewal, activation and rollback lifecycle.

### 3.3 Outbound message submission and delivery

1. A client submits a message to the service's own REST API using tenant-scoped credentials and a stable idempotency key.
2. The service validates sender authorization, recipients, content and configured limits before accepting the message.
3. The message is durably queued and routed using the tenant's configured transport: authenticated SMTP relay or direct-MX.
4. The service composes and signs MIME, applies rate and abuse controls, and records the transport result.
5. The client can poll message status and can receive configured webhook events.

The HTML part contract is defined in ADR 0251. To/Cc/Bcc semantics are defined in ADR 0253; attachment upload, storage, limits and errors in [ADR 0282](../adr/0282-attachments.md). The contract must preserve the distinction between *accepted by transport* and *delivered to recipient*. Ambiguous SMTP handoff must be represented explicitly; automatic retry or transport switching must not silently create duplicate messages.

### 3.4 Delivery events and webhooks

The target includes polling and webhooks for delivery lifecycle and bounce outcomes, including accepted, delivered, deferred, rejected/failed, bounced and complaint outcomes.

Webhook behavior must eventually define signing/authentication, replay protection, retry schedule, deduplication, ordering guarantees, endpoint lifecycle and payload minimization. Opens and clicks are not part of the current agreed scope.

### 3.5 Inbound email and mailboxes

1. Tenant receive domains are configured with MX records pointing to the service.
2. An inbound SMTP edge terminates TLS, applies admission and abuse controls, and routes accepted mail to a tenant and recipient mailbox.
3. The service stores and indexes mailbox content under tenant isolation and retention rules.
4. Authorized mailbox users access messages and attachments using IMAP and the mailbox API.
5. Mailbox authentication supports both OIDC/OAuth2 and service-managed credentials.

This capability requires a general inbound SMTP/MTA path, mailbox identity and lifecycle management, storage, quotas, deletion/retention, and spam/malware policy. The existing private Unix-socket DSN channel is for trusted delivery feedback only and does not provide any of these functions.

### 3.6 Deployment and operations

The product target is phased across local Docker/on-premises, Kubernetes, Azure, AWS and Google Cloud. Each deployment must preserve tenant isolation, transport behavior, certificate and secret boundaries, health/readiness semantics, observability and documented operational evidence.

The current repository has Docker packaging and a substantial Azure Terraform foundation. It does not yet provide equivalent deployment implementations for the other target environments, and current deployment artifacts do not establish production mail delivery or inbound readiness.

## 4. Agreed product decisions

| Topic | Decision |
|---|---|
| ACS relationship | Equivalent purpose/capabilities; no ACS wire/API/SDK compatibility requirement. |
| Outbound transport | Both relay and direct-MX are in scope; selection is per tenant. |
| Message content | HTML and attachments are in scope, in addition to plain text. |
| Client status | Polling plus webhooks for delivery and bounce lifecycle. |
| TLS certificate source | Operator-provided and automated ACME modes, for the service edge and MTA. |
| Inbound | In scope, with IMAP and API access to mailboxes. |
| Mailbox authentication | Both OIDC/OAuth2 and service-managed credentials. |
| Tenant DNS | Both manual instructions/verification and automated provider integrations. |
| Deployment targets | Docker/on-premises and Kubernetes, then Azure, AWS and Google Cloud. |

## 5. Existing implementation versus target

| Area | Present in repository | Gap to the agreed target |
|---|---|---|
| Multi-tenancy and administration | Organization and tenant administration, database isolation controls, sender and API-key administration. | Extend the functional model to mailbox users, inbound domains and mailbox authorization. |
| Domain and DNS | DNS ownership proof, periodic refresh, SPF/DMARC diagnostics and DKIM publication verification. | Automated tenant DNS writes, provider-specific authorization and inbound MX lifecycle. |
| DKIM | Protected key lifecycle, rotation/revocation, DNS publication checks and signing integrated with dispatch. | Production key custody, deployment acceptance and operational lifecycle evidence. |
| Outbound API | Opt-in REST submission and metadata-only status, idempotency, durable outbox and suppression; plain-text and HTML alternatives, Cc/Bcc and attachments. | Acceptance of large messages with real relays and storage services. |
| Delivery | MailKit transport to a configured authenticated TLS relay; isolated Postfix acceptance labs. | Production relay acceptance and production direct-MX adapter/operations. |
| Feedback | Trusted DSN parsing, private collector channel, bounce and suppression handling. | General inbound email. |
| TLS | Backend TLS configuration and reviewed certificate staging/renewal helpers. | Complete ACME issuance, scheduling, activation, monitoring and rollback. |
| Mailboxes | None. | Inbound MTA, mailbox storage and lifecycle, IMAP and mailbox API. |
| Deployment | Docker artifacts and Azure Terraform foundation. | Phased Kubernetes, AWS and Google Cloud deployment and live acceptance. |

## 6. Security and reliability invariants

- Tenant and mailbox identity must be derived from authenticated context; caller-supplied tenant identifiers never authorize access.
- Deny by default for sender, domain, mailbox, transport and DNS-provider permissions.
- Do not log message bodies, attachment contents, credentials, DKIM private material or raw SMTP diagnostics.
- Store message content and attachments only behind explicit retention and access controls; encrypt backups and sensitive data at rest.
- Keep HTTPS/MTA TLS certificates separate from DKIM signing keys and other application secrets.
- Preserve idempotency and represent uncertain handoffs; do not claim delivery from SMTP acceptance alone.
- Webhook consumers must be able to authenticate events and safely deduplicate retries.
- Inbound content is untrusted: define malware scanning, spam policy, parser limits, quarantine and safe attachment handling before enabling public ingress.
- Production readiness requires real transport, DNS, TLS, isolation, recovery and operational acceptance evidence; synthetic labs alone are insufficient.

## 7. Phased delivery proposal

The whole capability set remains the product target. The following order is intended to keep each increment reviewable and testable:

1. **Functional baseline and contracts:** actor/use-case model, state machines, errors, domain/DNS contract, security boundaries, volume and retention assumptions.
2. **Outbound API expansion:** HTML/attachments and explicit tenant transport selection; preserve current outbox/idempotency and DKIM fencing.
3. **Events and certificate lifecycle:** signed/retried webhooks and complete BYOC/ACME staging, activation, renewal and rollback for edge/MTA.
4. **Direct-MX operational path:** Postfix/MTA adapter, DNS/rDNS/IP policy, abuse protection, bounce feedback and acceptance labs.
5. **Inbound mailbox service:** SMTP reception, routing, storage, mailbox lifecycle, IMAP/API, OIDC/OAuth2 and local credentials, scanning and retention.
6. **Deployment expansion:** Kubernetes, AWS and Google Cloud after the common contracts and on-prem/Azure acceptance are stable.

Implementation remains test-first. Each increment should have acceptance criteria, unit/integration/browser tests as applicable, updated ADRs and documentation, and dated evidence tied to a commit and environment.

## 8. Open decisions for the functional specifications

These are not silently assumed by this draft:

- Supported DNS providers and the tenant-consent/credential model for automatic MX, SPF, DKIM, DMARC and ACME challenge changes.
- Mailbox model: aliases, shared mailboxes, catch-all, folders, quota, search, archive, deletion and retention.
- Mailbox authentication mapping, account recovery, revocation and interaction between local credentials and OIDC/OAuth2.
- Attachment count/size/type limits, inline content, malware scanner, quarantine and behavior when scanning is unavailable.
- Direct-MX topology: shared or dedicated IPs, PTR/rDNS and EHLO ownership, IP warm-up, per-tenant reputation and relay policy.
- Inbound spam/abuse policy, recipient validation, greylisting, quarantine and accepted message-size limits.
- Webhook signature format, delivery guarantees, retry/backoff, ordering, replay handling and destination validation.
- ACME account/key custody, DNS provider adapters, certificate hostnames, renewal thresholds, activation and rollback.
- Required SLOs, service scale, regional/data-residency requirements, retention periods, backup/restore objectives and operational roles.

The Poste-style Spec Kit workflow is now adopted. See [`specs/README.md`](../specs/README.md), the Rystem constitution in [`.specify/memory/constitution.md`](../.specify/memory/constitution.md), and the first feature specification for outbound HTML and attachments in [`specs/001-outbound-content/`](../specs/001-outbound-content/spec.md). The HTML content slice is implemented and its local verification is recorded in [`specs/evidenze.md`](../specs/evidenze.md); attachments and the other target capabilities remain incremental work, not production-ready claims.
