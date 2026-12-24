# Feature Specification: Deployment targets

**Feature Directory**: `specs/007-deployment`
**Created**: 2026-12-24
**Status**: Draft — no deployment capability described here is implemented or enabled
**Input**: Product-owner decisions: the MVP is an admin portal to configure domains, DNS and settings plus secure REST email sending that recipients accept as legitimate, **installed on Azure**, with both relay and direct-MX delivery. The local Docker Compose stack is a development and test environment only. Kubernetes and other clouds follow. Also [ADR 0250](../../adr/0250-expanded-email-platform-scope.md) and [ADR 0252](../../adr/0252-in-house-mail-servers-and-platform-decisions.md)

The Azure-first MVP changes the target order recorded in ADR 0250, ADR 0252 and `questioni-aperte.md` (Docker/on-premises and Kubernetes first). Those records need an update before implementation.

## User Scenarios & Testing

### User Story 1 — Install the MVP on Azure repeatably (Priority: P0) [007-US-01]

As a platform operator, I want to deploy the platform to my Azure subscription from reviewed code and one configuration, so that database, roles, secrets, identities and workloads are created without manual SQL or copied credentials.

**Why this priority**: It is the MVP. The repository has a private Azure foundation and acceptance workloads, not an installable product.
**Independent Test**: Deploy into an empty resource group of a dedicated subscription, then deploy a second environment from the same code with different values and compare the results.

**Acceptance Scenarios**

1. **007-AC-01** **Given** the documented prerequisites and a configuration file without secrets, **when** the deployment command completes, **then** the database is migrated, roles are provisioned and verified and all selected workloads are ready.
2. **007-AC-02** **Given** a completed deployment, **when** the command is run again unchanged, **then** no resource is replaced, no secret is regenerated and no data changes.
3. **007-AC-03** **Given** a failed step, **when** the command is rerun after correction, **then** it resumes without partial grants or duplicated resources.
4. **007-AC-04** **Given** a deployed environment, **when** its configuration, Terraform inputs, job logs and container settings are inspected, **then** no password, key or token appears in clear text and database access uses managed identities.

### User Story 2 — Use the portal privately and the API publicly (Priority: P0) [007-US-02]

As a tenant administrator and sending application, I want a private administration portal and a public TLS REST API, so that configuration is protected and applications can send from the Internet.

**Why this priority**: These are the two MVP interfaces.
**Independent Test**: From the Internet call the API and try the portal and data services; from the approved private path sign in, configure a domain with DKIM and create an API key.

**Acceptance Scenarios**

1. **007-AC-05** **Given** a deployment, **when** probed from the Internet, **then** only the API submission and message-status routes (and event polling once feature 003 delivers it) over TLS are reachable; portal, administration routes, database, vault, storage and registry are not.
2. **007-AC-06** **Given** an operator on the approved private path, **when** they sign in for the first time, **then** they must replace the per-installation initial password and can generate and publish a DKIM key.
3. **007-AC-07** **Given** two callers with different public addresses, **when** one exceeds the source rate limit, **then** the other is not throttled, and a caller-supplied forwarding header does not change its identity.
4. **007-AC-20** **Given** a renewed version of the gateway certificate in Key Vault, **when** the gateway next checks it, **then** it serves the new certificate without redeployment, while every other consumer stays on its pinned version.

### User Story 3 — Send legitimately through relay or direct-MX (Priority: P0) [007-US-03]

As a tenant, I want my messages sent through a relay or directly to recipient servers, signed and from a correctly identified address.

**Why this priority**: Both transports are part of the MVP.
**Independent Test**: Send through each transport to independent mailbox providers and inspect SPF, DKIM, DMARC, TLS and reverse DNS results.

**Acceptance Scenarios**

1. **007-AC-08** **Given** a relay transport, **when** a message is submitted, **then** it leaves over authenticated TLS with a DKIM signature aligned to the sender domain.
2. **007-AC-09** **Given** direct-MX is declared available, **when** a message is submitted, **then** it leaves from a static address whose reverse and forward records match the EHLO name.
3. **007-AC-10** **Given** the environment cannot use outbound port 25 or reverse DNS is not verified, **when** direct-MX is requested, **then** it is reported unavailable, relay remains usable and nothing is rerouted.
4. **007-AC-11** **Given** a permanent asynchronous bounce for a directly delivered message, **when** the bounce-only listener receives it over STARTTLS with the operator certificate, **then** the recipient state and suppression are updated, and relaying through the listener is refused.

### User Story 4 — Upgrade, roll back and restore (Priority: P0) [007-US-04]

As a platform operator, I want tested procedures, so that accepted messages are not lost or sent twice.

**Why this priority**: Accepting a submission makes the platform responsible for it.
**Independent Test**: Upgrade a populated test environment, roll back the images, restore the database to a point in time in an isolated environment.

**Acceptance Scenarios**

1. **007-AC-12** **Given** a release with a schema change, **when** it is deployed, **then** backup point, stop, migration, grants and verification complete before new processes serve.
2. **007-AC-13** **Given** schema, key ring or database lineage differ, **when** an image-only rollback is requested, **then** it is refused.
3. **007-AC-14** **Given** a restored environment, **when** it is started for verification, **then** no mail can leave it until uncertain handoffs have been reconciled.

### User Story 5 — Develop and test locally (Priority: P1) [007-US-05]

As a developer, I want a Compose stack with the same roles and provisioning, so that changes are tested before Azure.

**Why this priority**: It makes provisioning and flows testable without cloud cost.
**Independent Test**: Start the stack on a clean machine with synthetic secrets and a synthetic relay and run the end-to-end flow without external mail.

**Acceptance Scenarios**

1. **007-AC-15** **Given** a clean machine, **when** the documented command runs, **then** migration, the same grant files and every role guard pass and a synthetic send succeeds.
2. **007-AC-16** **Given** the stack, **when** ports are inspected, **then** only loopback ports are published and it is documented as not for production.

### User Story 6 — Kubernetes (Priority: P2) [007-US-06]

As a platform operator, I want to install on my own cluster with a versioned package.

**Why this priority**: First target after the Azure MVP.
**Independent Test**: Install on a disposable cluster with enforcing network policies; delete and scale pods during active sessions.

**Acceptance Scenarios**

1. **007-AC-17** **Given** valid values and existing secrets, **when** the package is installed, **then** ports 25, 465, 587 and 993 reach the matching roles with TLS terminated by MailHost and the client IP preserved.
2. **007-AC-18** **Given** a pod is terminated during SMTP or IMAP activity, **when** it drains, **then** no acknowledged message is lost.

### User Story 7 — AWS and Google Cloud (Priority: P3) [007-US-07]

As a platform operator, I want reviewed packaging for other providers without changing application contracts.

**Why this priority**: Depends on stable common contracts.
**Independent Test**: Offline infrastructure tests, then dedicated-account acceptance including object-store conformance.

**Acceptance Scenarios**

1. **007-AC-19** **Given** a provider object store, **when** the content-store conformance suite runs, **then** create-only writes, integrity and delete behavior pass before the provider is documented as supported.

### Edge Cases

- Subscription type not eligible for port 25, or changed later to a non-eligible type.
- Public IP replaced, reverse FQDN rejected because the forward record is missing, address on a blocklist.
- Vault secret without expiry, disabled or expired; rotation while processes run; lost DKIM wrapping key.
- Migration succeeds but grant provisioning fails; a migration recreated a function and dropped its grant; role already exists with another identity.
- Token acquisition failure, private DNS failure, resolver down, registry unreachable from the private network.
- Deployment runner unavailable; lost or locked Terraform state.
- Delivery host stopped during an SMTP handoff (outcome uncertain); two delivery paths claiming the same queue.
- Caller spoofing `X-Forwarded-For`; all callers behind one proxy address.

## Requirements

### Functional Requirements

#### Azure installation

- **007-FR-001**: All Azure resources MUST be declared in Terraform, disabled by default, tested with mocked providers, protected by destruction guards for stateful data and applied only after review.
- **007-FR-002**: One documented command, run from a deployment runner inside the private network, MUST orchestrate foundation, image build and publication, secret seeding, migration, provisioning, verification and workloads, and MUST be idempotent and resumable.
- **007-FR-003**: A documented, repeatable bootstrap MUST create protected remote Terraform state and the runner with no public data-plane access.
- **007-FR-004**: Workloads MUST pull images by digest from the private registry. Public network access to registry, database, vault and storage MUST NOT be enabled to complete a deployment.

#### Database, identities and secrets

- **007-FR-005**: Migration MUST run as a one-shot job with a schema-owner identity, and role provisioning as a one-shot job with a database administrator identity; neither identity is attached to a serving workload.
- **007-FR-006**: Provisioning MUST be a versioned, idempotent reconciliation of identities and exact grants for every capability, MUST re-run after every migration, MUST refuse a role bound to a different identity and MUST be verified by the existing privilege guards.
- **007-FR-007**: Database access MUST use a distinct managed identity per capability. Password authentication on the Azure database MUST stay disabled.
- **007-FR-008**: Runtime secrets (DKIM wrapping key, relay credentials and their encryption key, TLS keys, initial administrator password) MUST be held in Key Vault with expiry, referenced by pinned version, readable only by the workload that needs each one and never present in Terraform inputs, images or logs. The one exception to pinning is the Application Gateway certificate: it MUST be referenced without a version so renewals are picked up (006-FR-027), with gateway read access to that secret only.
- **007-FR-009**: Generated secrets MUST be created once and never overwritten by a rerun; rotation MUST be an explicit documented operation.

#### Access

- **007-FR-010**: The submission API MUST be public over TLS with a publicly trusted certificate, limited to the submission, status and (once feature 003 delivers it) event polling routes, protected by a web application firewall and source rate limits.
- **007-FR-011**: The portal and administration API MUST be reachable only through an approved private path by default.
- **007-FR-012**: The API MUST identify the caller's network address from a trusted proxy chain only, so that source limits are per caller and cannot be spoofed.
- **007-FR-013**: Traffic between edge, application, database, vault and storage MUST use verified TLS.

#### Delivery

- **007-FR-014**: The deployment MUST support the `delivery` role of feature 002 for relay and direct-MX, running where source address and reverse DNS are controllable. Direct-MX MUST NOT run on Container Apps.
- **007-FR-015**: A direct-MX environment MUST use static, enumerated egress addresses with forward-confirmed reverse DNS matching the EHLO name. Availability is decided only by the delivery-node preflight of 002-FR-047 and 002-FR-048; deployment MUST NOT override it.
- **007-FR-016**: Where the subscription does not permit outbound port 25, the `delivery` role MUST run for direct-MX on a host outside Azure (002-FR-049) or direct-MX is unavailable; relay MUST NOT be substituted implicitly and no database endpoint is exposed publicly.
- **007-FR-017**: Production direct-MX MUST have the bounce-only listener on Azure: the `mx` role of feature 004 for the return-path domain only, without mailboxes, object storage or content scanning, using operator certificate files (006-US-02). This also applies when `delivery` runs outside Azure.
- **007-FR-018**: The deployment MUST provide a validating DNS resolver on a private address to workloads that require one.

#### Lifecycle and operations

- **007-FR-019**: Database point-in-time restore, key-ring and vault recovery MUST be documented and drilled; content encryption and DKIM keys MUST be recoverable independently of the workloads.
- **007-FR-020**: Upgrades MUST follow the order backup point, stop, migrate, provision, verify, start. Image-only rollback MUST be refused when schema, key ring or database lineage differ.
- **007-FR-021**: A restore MUST be performed with mail egress blocked.
- **007-FR-022**: Operators MUST receive alerts for API unavailability, database health, workload restarts, delivery queue age and failures, certificate and secret expiry and backup problems, without message data in logs or telemetry.

#### Local development and later targets

- **007-FR-023**: The Compose stack MUST provide web, workers, PostgreSQL, resolver and a synthetic relay using the same grant files, later extended with MailHost roles, S3-compatible storage, ClamAV, telemetry and test peers. It MUST publish only loopback ports, contain no default credentials and be documented as development and test only.
- **007-FR-024**: Release images MUST run as non-root with a read-only root filesystem, use digest-pinned bases and contain no secrets or environment-specific values.
- **007-FR-025**: Every mail listener and role MUST be disabled unless explicitly enabled.
- **007-FR-026**: Every MailHost role MUST meet the [host contract](plan.md#mailhost-host-contract): TLS terminated in MailHost, real client IP (preserved or through PROXY protocol v2 from trusted peers only), fixed container ports, private health endpoints and bounded drain without losing acknowledged work.
- **007-FR-027**: A target MUST be documented as supported only after its gate evidence is recorded for an identified revision and environment.

### Cloud provider constraints

Verified against provider documentation on 2026-12-24. Re-verify before each external acceptance.

| Provider | Outbound TCP 25 | Reverse DNS | Source |
|---|---|---|---|
| Azure | Open for VMs and Azure Firewall on Enterprise Agreement and MCA-E subscriptions; blocked by default but removable on Enterprise Dev/Test; blocked on all other types. Unsupported for PaaS resources other than App Service/Functions with virtual network integration. Authenticated relay on 587 is not restricted. | `ReverseFqdn` on a public IPv4 address after the forward record resolves to it; not supported for App Service or Application Gateway. | [Outbound SMTP](https://learn.microsoft.com/en-us/troubleshoot/azure/virtual-network/troubleshoot-outbound-smtp-connectivity) (2026-07-16), [reverse DNS](https://learn.microsoft.com/en-us/azure/dns/dns-reverse-dns-for-azure-services) |
| AWS | EC2 blocks public destinations by default; removal by request per Region, which may be refused. | Can be requested for Elastic IPs; needs a matching A record. | [EC2 quotas](https://docs.aws.amazon.com/AWSEC2/latest/UserGuide/ec2-resource-limits.html), [removal request](https://repost.aws/knowledge-center/ec2-port-25-throttle) |
| Google Cloud | Blocked by default to external addresses; removed automatically for projects Google considers low risk. 465 and 587 are not blocked. | Only on a VM's primary network interface; not on Cloud NAT or load balancers. | [Blocked traffic](https://docs.cloud.google.com/firewall/docs/firewalls#blockedtraffic), [PTR](https://docs.cloud.google.com/compute/docs/instances/create-ptr-record) |

Azure App Service custom containers expose one HTTP port ([documentation](https://learn.microsoft.com/en-us/azure/app-service/configure-custom-container)) and cannot accept SMTP or IMAP.

### Proposed defaults (review)

Chosen so work is not blocked; not approved product decisions.

| ID | Proposed default (review) |
|---|---|
| 007-PD-01 | Web portal, API and non-delivery workers run on Azure Container Apps, extending the existing Terraform; AKS is not used for the MVP. |
| 007-PD-02 | One small Linux VM in the VNet (the mail VM) runs the validating resolver and the `delivery` role. |
| 007-PD-03 | The subscription is Enterprise Agreement or MCA-E, so the mail VM sends directly with its own static public IP. Otherwise: `delivery` for direct-MX runs on an operator-supplied Linux host outside Azure with static IP and PTR, connected through a site-to-site VPN and authenticating to Azure with an Azure Arc managed identity. |
| 007-PD-04 | Public API through Application Gateway WAF v2 in front of Container Apps; the API app has an NGINX sidecar with the existing route admission. |
| 007-PD-05 | Private portal access through a point-to-site VPN with Entra ID sign-in. |
| 007-PD-06 | The deployment command runs on a private runner VM; CI holds no Azure credentials. |
| 007-PD-07 | MVP relay sending starts on the existing Container Apps dispatch worker; it is retired when the `delivery` role is accepted. |
| 007-PD-08 | MVP content is text and HTML; attachments, mailboxes, IMAP and inbound mail other than bounce reception are not part of it. |
| 007-PD-09 | API, portal and backend certificates are held in Key Vault (issued or imported by the operator, automatic renewal where Key Vault's integrated authorities apply). Microsoft free managed certificates are not used. The bounce listener uses operator certificate files delivered from Key Vault; in-house ACME follows feature 006 after the MVP. |
| 007-PD-10 | Single region, zone redundancy not enabled; two replicas for the API, one for portal and each worker. |
| 007-PD-11 | Upgrades are stop-and-migrate within a maintenance window. |
| 007-PD-12 | IPv4 only for mail egress and ingress. |
| 007-PD-13 | Kubernetes packaging is one Helm chart. |
| 007-PD-14 | Local and Kubernetes object storage is SeaweedFS S3 for tests; production clusters use an external S3-compatible store that passes conformance. |
| 007-PD-15 | Order after the MVP: remaining mail roles on Azure, Kubernetes, AWS, Google Cloud. |
| 007-PD-16 | Drain deadline 120 s for SMTP and delivery, 30 s for IMAP; the platform stop timeout is longer. |
| 007-PD-17 | After the MVP, the webhook sender of feature 003 runs as its own Container Apps worker (runtime profile `Webhooks`, one replica, no ingress, own identity and database role). |

### Capacity and service-level placeholders

Placeholders pending OQ-012; not commitments.

| Objective | Placeholder |
|---|---|
| Public API availability | 99.9% monthly (review) |
| Portal availability | 99.5% monthly (review) |
| Accept to first delivery attempt, p95 | 60 s (review) |
| Recovery point / recovery time | 5 minutes / 4 hours (review) |
| Tenants, messages per day, peak submissions per second, stored bytes | TBD before sizing and load acceptance |

### Phase gates

Proposed answer to OQ-013.

| Gate | Evidence required |
|---|---|
| GM-A Azure MVP, relay | Green CI for provisioning, Terraform and stack tests; reviewed plan; deployment and rerun in a dedicated subscription; exposure, identity and secret checks; 006-US-01 with its external checks (trusted certificates, gateway rotation without redeployment, served expiry visible); portal domain and DKIM setup; API send through the relay accepted by independent providers with SPF, DKIM and DMARC passing; restore drill, upgrade and rollback. |
| GM-B Azure MVP, direct-MX | GM-A; feature 002; the 004 bounce-only listener deployed with operator certificate files (006-US-02), STARTTLS verified from the Internet with and without SNI, relaying refused and a real bounce processed; outbound port 25 and reverse DNS verified; direct sends to independent providers with authentication and TLS results; pause and limits exercised. The MVP is complete when GM-A and GM-B pass. |
| G1 Kubernetes | MVP gates; disposable-cluster install, scale, drain, network-policy and failure tests; then a real cluster. |
| G2 AWS | G1; offline tests; live deployment; port 25 approval; object-store conformance; restore and rollback. |
| G3 Google Cloud | G1; the G2 list for Google Cloud with a native object-store adapter. |

Every gate also requires no open critical security finding on exposed interfaces, runbooks, and evidence in `specs/evidenze.md`.

### Key Entities

- **Release**: revision, image digests, schema version and configuration hashes.
- **Deployment environment**: one installation with database lineage, keys, hostnames, enabled roles and declared direct-MX availability.
- **Capability identity**: a managed identity mapped to one least-privilege database role.
- **Egress identity**: public address, reverse DNS name and EHLO name used by delivery.
- **Gate record**: evidence allowing a target to be called supported.

## Success Criteria

- **007-SC-001**: A second environment is created from the same code and a new configuration with no manual SQL and no manual secret copy other than operator-supplied certificates and relay credentials.
- **007-SC-002**: Internet probing finds only the documented public API routes and, with direct-MX, the bounce listener on TCP 25.
- **007-SC-003**: API messages sent by both transports pass SPF, DKIM and DMARC at independent recipients; inbox placement is not guaranteed.
- **007-SC-004**: A restore drill records measured recovery point and time and sends no mail.
- **007-SC-005**: Each supported target has a complete dated gate record.

## Assumptions and Boundaries

- Protocol behavior, transport selection, delivery engine, bounce processing, DNS automation and certificates automation belong to features 001–006, 008 and 009; this feature deploys and operates them.
- One region. Multi-region and data-residency placement are out of scope until OQ-012.
- IP warm-up, reputation and blocklist handling follow OQ-009 and feature 002.
- Docker Compose on a server and on-premises production are not supported targets until the product owner decides otherwise.
- Nothing here authorizes creating cloud resources, spending money or publishing images.

## Existing Behavior and Gap

The Azure foundation is in [`infra/azure/network`](../../infra/azure/network); see [`docs/azure-deployment.md`](../../docs/azure-deployment.md) and [`docs/azure-runtime-rollout.md`](../../docs/azure-runtime-rollout.md). Everything is opt-in and no live deployment or acceptance has been recorded.

| Area | Present | Missing for the MVP |
|---|---|---|
| Network and data | VNet, private PostgreSQL 17 (Entra only, 35-day backups), private Key Vault, ACR, Blob, private DNS, internal Container Apps environment | Subnets for gateway, mail VM and VPN; NSGs; committed provider lock |
| State and execution | Gates documented ([`azure-terraform-state.md`](../../docs/azure-terraform-state.md)) | State bootstrap, private runner, deployment command; no way to push to the private registry |
| Database setup | Identity per capability; review-only principal SQL that refuses existing roles; manual grants in [`database-runtime.md`](../../docs/database-runtime.md) | Database creation exists but no migration job, owner or administrator identity, grant automation or repeatable reconciliation |
| Secrets | Version-pinned loading of three slots; scoped readers | Secret and key generation and seeding; key-creation permission; relay credential key slot; initial password delivery |
| Portal and admin API | Acceptance workloads: `Administration` profile and portal, one replica, environment or VNet only | DKIM key management is not enabled in the admin app; private access path and name resolution for operators |
| Public API | Isolated `EmailApi` and email edge, internal TCP only | Any public entry; client address behind proxies (all callers would share one 30/minute source bucket, [ADR 0040](../../adr/0040-api-key-ingress.md), [ADR 0209](../../adr/0209-dedicated-email-edge-image.md)); gateway health path |
| Workers | Dispatch (relay), DNS refresh and retention, disabled until `activate` | Operational activation after verified provisioning |
| Delivery | Single platform relay | `delivery` role (feature 002), mail VM, static egress, reverse DNS, bounce reception |
| DNS resolver | Workloads require a private validating resolver | Terraform does not create one |
| Telemetry | Disconnected monitoring, optional private collector, no log export | Alerts and usable redacted logs |
| Recovery | Offline evidence and rollback review tools | Drill, runbook, mail-egress block on restore |
| Images | `application` image; portal and edge contexts prepared by tools from a CI export | Committed frontend lockfile; build on the runner; `mailhost` image |

The App Service health, key-ring and proxy acceptance modes ([ADR 0236](../../adr/0236-private-app-service-health-foundation.md)–[0249](../../adr/0249-app-service-proxy-inventory-binding.md)) are not used by the MVP. Locally, [`deploy/compose.yml`](../../deploy/compose.yml) is a private reference without database or automation.

## Verification

See [implementation plan](plan.md), [tasks](tasks.md) and [evidence matrix](../evidenze.md). Static and contract tests are observed failing before implementation. Mocked Terraform plans do not establish Azure behavior, deliverability or production readiness.

Related open questions: OQ-009, OQ-011, OQ-012, OQ-013 in [`questioni-aperte.md`](../questioni-aperte.md).
