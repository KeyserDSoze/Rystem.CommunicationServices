# Feature Specification: Deployment targets

**Feature Directory**: `specs/007-deployment`
**Created**: 2026-12-24
**Status**: Draft — the AKS installation (ADR 0275: Helm chart, Terraform, installer) exists with offline tests and a local rehearsal and replaces the Container Apps and mail VM installation; where this document still describes those, AKS applies. Nothing has been deployed to a real subscription and no gate is passed
**Input**: Product-owner decisions: the MVP is an admin portal to configure domains, DNS and settings plus secure REST email sending that recipients accept as legitimate, **installed on Azure**, with both relay and direct-MX delivery. The local Docker Compose stack is a development and test environment only. Kubernetes and other clouds follow. Also [ADR 0250](../../adr/0250-expanded-email-platform-scope.md) and [ADR 0252](../../adr/0252-in-house-mail-servers-and-platform-decisions.md)

**Owner decisions of 2026-12-24** (replace the earlier proposed defaults on access):

1. After the DNS work, the Azure installation comes first, with **relay** delivery; direct-MX is not part of it yet.
2. **Economy access**: the public API and the admin portal are published by Azure Container Apps ingress with free managed certificates; the portal is restricted to an operator IP allow list, in addition to mandatory MFA. **No Application Gateway and no VPN** (about EUR 435 per month less).

**Owner decision of 2026-12-25**: the portal and the API stay on Container Apps as above. The mail server is an option of the same installation, off by default: `mx`, `imap`, `submission`, optionally `delivery`, and ClamAV on **one Linux VM** with 8 GB RAM, a static public IP and a disk ([ADR 0264](../../adr/0264-azure-relay-installation-economy-access.md), amendment).

**Owner decision of 2026-12-26** ([ADR 0274](../../adr/0274-azure-kubernetes-installation-and-scaling.md)): everything runs on **Azure Kubernetes Service**, and everything must scale with traffic. AKS **replaces** the Container Apps and mail VM installation above; where the two differ, this decision wins.

**Owner requirement of 2026-12-26**: the AKS installation is **composable**. Each operator chooses node sizes and counts, per-service minimum and maximum replicas and autoscaling on or off, database size and high availability, cluster SLA tier and zones, and mail roles and direct delivery on or off, with ready presets (economy, high availability) that can be overridden field by field.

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

### User Story 2 — Use the portal from operator addresses and the API publicly (Priority: P0) [007-US-02]

As a tenant administrator and sending application, I want an administration portal restricted to operator addresses and a public TLS REST API, so that configuration is protected and applications can send from the Internet.

**Why this priority**: These are the two MVP interfaces.
**Independent Test**: From an address outside the allow list call the API and try the portal and data services; from an allowed address sign in, configure a domain with DKIM and create an API key.

**Acceptance Scenarios**

1. **007-AC-05** **Given** a deployment, **when** probed from the Internet, **then** over TLS only the API submission, message-status and OpenAPI routes (and event polling once feature 003 delivers it) answer; from an address outside the operator ranges the portal and administration routes are refused; database, vault and storage are unreachable and the registry refuses unauthenticated access.
2. **007-AC-06** **Given** an operator at an allowed address, **when** they sign in for the first time, **then** they must replace the per-installation initial password, enroll a second factor and can generate and publish a DKIM key.
3. **007-AC-07** **Given** two callers with different public addresses, **when** one exceeds the source rate limit, **then** the other is not throttled, and a caller-supplied forwarding header does not change its identity.
4. **007-AC-20** **Given** a custom API name with a free managed certificate, **when** the certificate nears expiry, **then** Azure renews it without redeployment, and the portal keeps being served with the platform certificate.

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

### User Story 6 — Azure Kubernetes Service (Priority: P0) [007-US-06]

As a platform operator, I want to install on AKS with a versioned package that I compose to my size and budget, and that follows the traffic.

**Why this priority**: Owner decision of 2026-12-26; it replaces the Container Apps and mail VM installation. The same package stays usable on another Kubernetes cluster where only Azure services are swapped.
**Independent Test**: Install the economy preset and the high-availability preset on disposable clusters with enforcing network policies; override single fields; add and remove pods during active sessions and deliveries.

**Acceptance Scenarios**

1. **007-AC-17** **Given** valid values and existing secrets, **when** the package is installed, **then** ports 25, 465, 587 and 993 reach the matching roles with TLS terminated by MailHost and the client IP preserved.
2. **007-AC-18** **Given** a pod is terminated during SMTP or IMAP activity, **when** it drains, **then** no acknowledged message is lost.
3. **007-AC-21** **Given** several replicas of a service, **when** replicas are added or removed under load, **then** every message is handed over once, sessions continue, tenant limits still hold and the database connection limit is not exceeded.
4. **007-AC-22** **Given** a preset, **when** the operator overrides node sizes or counts, replicas, autoscaling, database size or high availability, SLA tier, zones, mail roles or direct delivery, **then** only those choices change, and an inconsistent combination is refused before anything is created.
5. **007-AC-23** **Given** one replica of each selected service and autoscaling off, **when** installed, **then** the installation is complete and supported.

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
- Installation interrupted; lost or locked Terraform state.
- Delivery host stopped during an SMTP handoff (outcome uncertain); two delivery paths claiming the same queue.
- Caller spoofing `X-Forwarded-For`; all callers behind one proxy address.
- The operator's public address changes and the portal refuses them until the allow list is applied again.
- A managed certificate cannot be issued or renewed (missing CNAME or TXT record, CAA without `digicert.com`, IP restriction on the app).

## Requirements

### Functional Requirements

#### Azure installation

- **007-FR-001**: All Azure resources MUST be declared in Terraform, disabled by default, tested with mocked providers, protected by destruction guards for stateful data and applied only after review.
- **007-FR-002**: One documented command, run from an operator workstation that uses only the Azure management API (data-plane work runs as jobs inside the virtual network), MUST orchestrate foundation, image build and publication, secret seeding, migration, provisioning, verification and workloads, and MUST be idempotent and resumable.
- **007-FR-003**: Terraform state MUST be kept private and backed up; it MUST NOT contain runtime secrets. **Proposed default (review)**: GM-A keeps it next to the installation settings on the operator workstation (007-PD-18); protected remote state is required before a team operates one installation.
- **007-FR-004**: Workloads MUST pull images by digest from the installation's registry with a managed identity; anonymous and administrator access to the registry MUST be disabled. Public network access to database, vault and storage MUST NOT be enabled, also to complete a deployment. **Proposed default (review)**: the registry is Basic, with a public endpoint that requires Entra ID, so the images (public code only) can be built from a workstation.

#### Database, identities and secrets

- **007-FR-005**: Migration MUST run as a one-shot job with a schema-owner identity, and role provisioning as a one-shot job with a database administrator identity; neither identity is attached to a serving workload.
- **007-FR-006**: Provisioning MUST be a versioned, idempotent reconciliation of identities and exact grants for every capability, MUST re-run after every migration, MUST refuse a role bound to a different identity and MUST be verified by the existing privilege guards.
- **007-FR-007**: Database access MUST use a distinct managed identity per capability. Password authentication on the Azure database MUST stay disabled.
- **007-FR-008**: Runtime secrets (DKIM, relay-credential and DNS-credential encryption keys, backend TLS key and password, initial administrator password) MUST be held in Key Vault, referenced by pinned version, readable only by the workload that needs each one and never present in Terraform inputs or state, images or logs. Expiry is set where it is meaningful (TLS); losing an encryption key loses data, so those have none. The initial administrator password is supplied by the operator and read unpinned by the migration job only. Relay credentials are entered in the portal and stored encrypted in the database.
- **007-FR-009**: Generated secrets MUST be created once and never overwritten by a rerun; rotation MUST be an explicit documented operation.

#### Access

- **007-FR-010**: The submission API MUST be public over TLS with a publicly trusted certificate, limited to the submission, status, OpenAPI and (once feature 003 delivers it) event polling routes, protected by source rate limits. GM-A has no web application firewall (owner decision, 007-PD-04).
- **007-FR-011**: The portal and administration API MUST be reachable only from the configured operator IPv4 ranges (deny by default, at least one range, none wider than /16, no private or unspecified range), and MUST keep mandatory MFA.
- **007-FR-012**: The API MUST identify the caller's network address from a trusted proxy chain only, so that source limits are per caller and cannot be spoofed.
- **007-FR-013**: Traffic between edge, application, database, vault and storage MUST use verified TLS.

#### Delivery

- **007-FR-014**: The deployment MUST support the `delivery` role of feature 002 for relay and direct-MX, running where source address and reverse DNS are controllable. Direct-MX MUST NOT run on Container Apps.
- **007-FR-015**: A direct-MX environment MUST use static, enumerated egress addresses with forward-confirmed reverse DNS matching the EHLO name. Availability is decided only by the delivery-node preflight of 002-FR-047 and 002-FR-048; deployment MUST NOT override it.
- **007-FR-016**: Where the subscription does not permit outbound port 25, the `delivery` role MUST run for direct-MX on a host outside Azure (002-FR-049) or direct-MX is unavailable; relay MUST NOT be substituted implicitly and no database endpoint is exposed publicly.
- **007-FR-017**: Production direct-MX MUST have the bounce-only listener on Azure: the `mx` role of feature 004 for the return-path domain only, without mailboxes, object storage or content scanning, using operator certificate files (006-US-02). This also applies when `delivery` runs outside Azure.
- **007-FR-018**: The deployment MUST provide a DNSSEC-validating resolver on a private or loopback address to workloads that query DNS.
- **007-FR-028**: The Azure mail server MUST be optional and off by default, expose only TCP 25, 465, 587 and 993 beside the HTTPS page of mail users (certificates use DNS challenges), be deployed without a management port, use workload identities for database, storage and vault, and receive no secret through Terraform, its settings or command lines. Removing it MUST need an explicit instruction and MUST keep stored mail and its key.
- **007-FR-029**: Mail hosts MUST be stopped while an upgrade changes the database, and MUST start by themselves, with secrets read again, after a restart or a crash of the server.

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

#### Kubernetes and scaling

- **007-FR-030**: No application role MAY assume a number of replicas or a set of installed roles. Limits that protect accounts or tenants MUST hold across replicas; workers MUST be safe to run more than once; sessions and protected data MUST be readable by every replica.
- **007-FR-031**: The AKS installation MUST be composable as in the owner requirement of 2026-12-26, with presets overridable field by field and validated before resources are created.
- **007-FR-032**: Every role MUST offer liveness and readiness, report not ready while draining, and let work in flight finish within a configurable time. Scaling signals beyond CPU (due delivery units, open connections) MUST carry no tenant data and be off unless configured.
- **007-FR-033**: Database pools MUST be bounded per capability and configurable, and the installation MUST refuse replica maximums whose connections exceed what the database allows.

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
| 007-PD-01 | **Owner decision 2026-12-26** (replaces "Container Apps, not AKS"): every workload runs on AKS; Azure PostgreSQL, Blob and Key Vault stay outside the cluster. The Container Apps and mail VM installation is retired when the AKS one is accepted. |
| 007-PD-02 | GM-B only: one small Linux VM in the VNet (the mail VM) runs the `delivery` role and its resolver. GM-A has no VM: the resolver is a sidecar of the portal and DNS refresh workloads. |
| 007-PD-03 | The subscription is Enterprise Agreement or MCA-E, so the mail VM sends directly with its own static public IP. Otherwise: `delivery` for direct-MX runs on an operator-supplied Linux host outside Azure with static IP and PTR, connected through a site-to-site VPN and authenticating to Azure with an Azure Arc managed identity. |
| 007-PD-04 | **Owner decision 2026-12-24**: the public API is Container Apps external ingress; no Application Gateway and no WAF. An NGINX sidecar keeps the existing route admission and rate limits. |
| 007-PD-05 | **Owner decision 2026-12-24**: the portal is Container Apps external ingress with an operator IP allow list and mandatory MFA; no VPN. |
| 007-PD-06 | The installation command runs on an operator workstation with the Azure CLI, Terraform and git; no runner VM; CI holds no Azure credentials. |
| 007-PD-07 | MVP relay sending starts on the existing Container Apps dispatch worker; it is retired when the `delivery` role is accepted. |
| 007-PD-08 | MVP content is text and HTML; attachments, mailboxes, IMAP and inbound mail other than bounce reception are not part of it. |
| 007-PD-09 | **Owner decision 2026-12-24**: free managed certificates. A custom API name gets an Azure managed certificate; the portal uses the platform host name and certificate, because a managed certificate cannot be issued or renewed for an app with IP restrictions. The internal edge-to-application certificate is generated inside the network and kept in Key Vault. The bounce listener (GM-B) uses operator certificate files; in-house ACME follows feature 006 after the MVP. |
| 007-PD-10 | Single region. **Owner requirement 2026-12-26**: zones, SLA tier, replicas, autoscaling and database high availability are the operator's choice; the economy preset runs one replica of each without them. |
| 007-PD-11 | Upgrades are stop-and-migrate within a maintenance window. |
| 007-PD-12 | IPv4 only for mail egress and ingress. |
| 007-PD-13 | Kubernetes packaging is one Helm chart; on AKS the infrastructure is Terraform and the installer offers the presets. |
| 007-PD-14 | Local and Kubernetes object storage is SeaweedFS S3 for tests; production clusters use an external S3-compatible store that passes conformance. |
| 007-PD-15 | Order: AKS (owner decision 2026-12-26), then AWS and Google Cloud. |
| 007-PD-16 | Drain deadlines are settings (1–600 s): 120 s by default for MX, delivery and the web dispatcher, 30 s for submission and IMAP; the platform stop timeout is longer. |
| 007-PD-17 | The webhook sender of feature 003 runs as its own worker (runtime profile `Webhooks`, no ingress, own identity and database role); on AKS it scales with the deliveries waiting ([ADR 0281](../../adr/0281-signed-webhooks.md)). |
| 007-PD-18 | Economy data tier: PostgreSQL Burstable B1ms (32 GiB, 35-day point-in-time restore), Basic registry, locally redundant blob storage, local Terraform state. A larger database SKU is a configuration change. |
| 007-PD-19 | The application is told not to require authenticated DNS data: the resolver rejects invalid DNSSEC, and unsigned customer zones stay usable. |
| 007-PD-20 | **Owner decision 2026-12-25**: optional mail server on one VM (`Standard_B2as_v2`). Proposed (review): Docker Compose under systemd, deployment through run command, Let's Encrypt HTTP-01 on the VM, relay as the way out unless `direct_delivery` is on. It replaces the external host of 007-PD-03 and the bounce-only listener of 007-FR-017 for this installation. |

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
| GM-A Azure MVP, relay | Green CI for provisioning, Terraform and stack tests; reviewed plan; deployment and rerun in a dedicated subscription; exposure, identity and secret checks; the portal refused from an address outside the allow list; 006-US-01 with its external checks (trusted certificates on both host names, managed certificate issued for a custom API name, served expiry visible); portal domain and DKIM setup; API send through the relay accepted by independent providers with SPF, DKIM and DMARC passing; restore drill, upgrade and rollback. |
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

The GM-A installation is [`infra/azure/install`](../../infra/azure/install) with [`tools/azure/install.py`](../../tools/azure/install.py); see [`docs/azure-install.md`](../../docs/azure-install.md). The older opt-in acceptance foundation in [`infra/azure/network`](../../infra/azure/network) ([`docs/azure-deployment.md`](../../docs/azure-deployment.md)) is not used by it. No live deployment or acceptance has been recorded for either.

| Area | Present (offline tested) | Missing for the gates |
|---|---|---|
| Network and data | VNet, private PostgreSQL 17 (Entra only, 35-day backups), private Key Vault and Blob, Basic registry, private DNS, public Container Apps environment | Live verification |
| Installation | One command with read-only preflight checks; image builds; seed, prepare (creates the database), migrate and grant jobs; secrets pinned by version | Run in a real subscription; protected remote state |
| Portal and API | External ingress, operator allow list, NGINX sidecars, managed certificate binding for a custom API name | Live exposure and client-address checks |
| Workers | Dispatch (relay configured in the portal), DNS refresh with resolver sidecar, retention | Live relay send |
| Certificates | Platform and managed certificates | Served-expiry view of 006 |
| DNS automation | Azure DNS, Cloudflare, Route 53 and Google Cloud DNS selectable in the settings | Acceptance with real provider accounts |
| Delivery | Relay | Live direct sends from the mail server on a subscription with port 25 open |
| Mail server (optional) | VM with `mx`, `imap`, `submission`, optional `delivery`, ClamAV; managed identities; certificates; reverse DNS; install, update and removal; rehearsed locally with stand-ins for Azure | Live deployment, real certificate authority and identities, mail programs, external providers, alerts |
| Telemetry | Container logs to Log Analytics with a daily cap | Alerts |
| Recovery | Point-in-time restore, soft delete, purge protection, offline review tools | Drill, upgrade and rollback runbook, mail-egress block on restore |

The App Service health, key-ring and proxy acceptance modes ([ADR 0236](../../adr/0236-private-app-service-health-foundation.md)–[0249](../../adr/0249-app-service-proxy-inventory-binding.md)) are not used by the MVP.

## Verification

See [implementation plan](plan.md), [tasks](tasks.md) and [evidence matrix](../evidenze.md). Static and contract tests are observed failing before implementation. Mocked Terraform plans do not establish Azure behavior, deliverability or production readiness.

Related open questions: OQ-009, OQ-012, OQ-015, OQ-016, OQ-023 in [`questioni-aperte.md`](../questioni-aperte.md).
