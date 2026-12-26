# Implementation Plan: Deployment targets

**Branch**: `main` | **Feature Directory**: `specs/007-deployment` | **Date**: 2026-12-24 | **Spec**: [spec.md](./spec.md)

## Summary

> Since 2026-12-26 the Azure installation is AKS ([ADR 0275](../../adr/0275-aks-chart-terraform-and-installer.md), [docs](../../docs/azure-install.md)). The Container Apps and mail VM design described below was removed; it stays here as history.

GM-A, the relay MVP, is one command from an operator workstation: Terraform builds a small private data tier and a public Container Apps environment, images are built by the registry, and jobs inside the virtual network create secrets, map identities, migrate and grant. Access follows the owner's economy decision of 2026-12-24 (managed certificates, operator IP allow list, no Application Gateway, no VPN). Direct-MX (GM-B) adds a mail VM when features 002 and bounce reception exist. Docker Compose stays as the development and test environment. Kubernetes, AWS and Google Cloud follow.

## Technical Context

**Language/Version**: .NET 11; SDK selected by `global.json`; Python 3 for tools and tests; POSIX shell for jobs
**Primary Dependencies**: Terraform (CI pins 1.12.2, AzureRM 4.x), Azure CLI, Azure Container Apps and jobs, PostgreSQL Flexible Server, Key Vault, ACR, Unbound, NGINX; a Linux VM only for GM-B
**Storage**: PostgreSQL; Blob for the key ring (message content storage only when attachments arrive)
**Testing**: `terraform test` with mocked providers, Python `unittest`, xUnit with real PostgreSQL, Compose end-to-end, dedicated-subscription acceptance
**Target Platform**: Azure; Docker for development; later Kubernetes, AWS, Google Cloud
**Project Type**: Modular monolith with web API, workers and mail host
**Performance/Scale**: Placeholders in the specification; NEEDS CLARIFICATION (OQ-012)
**Constraints**: Private by default, managed identities, no secrets in state inputs or logs, exact schema-version guards, no automatic apply

## Constitution Check

- [x] Domain boundaries are preserved: host configuration, infrastructure adapters and deployment code only.
- [x] Test-first static, integration and acceptance coverage is planned.
- [x] Least privilege, deny-by-default network and allow-listed administration are covered.
- [x] Secret custody, payload privacy and recovery are addressed.
- [x] Uncertain handoffs, upgrade, rollback and per-gate evidence are explicit.
- [x] ADRs and operations documentation are tasks.

## Design and Research

### Azure MVP topology (GM-A)

```text
Applications ─TLS─> Container Apps ingress ─> api    [edge NGINX ─TLS(loopback)─ application]
Operator IPs ─TLS─> Container Apps ingress ─> portal [edge NGINX ─TLS(loopback)─ application + resolver]
No ingress:  dispatch ──587/465──> relay    dns [application + resolver]    retention
Jobs:        seed, db-prepare, db-migrate, db-grant
Private:     PostgreSQL (delegated subnet), Key Vault and Blob (private endpoints)
Registry:    Basic, Entra ID only (public code images)
Workstation: Terraform, Azure CLI, git ──> Azure management API only
```

The installation is its own Terraform root, `infra/azure/install`, so that the acceptance foundation in `infra/azure/network` (internal environment, review gates) keeps its contract. It reuses the same grant files, runtime profiles and role names.

### Subscription decision

The operator declares the subscription type; the declaration is confirmed by a connectivity test from the mail VM. No reliable offline test is assumed.

- **Eligible (Enterprise Agreement, MCA-E, or approved Dev/Test exemption)**: the mail VM has a Standard static public IP on its network interface (no NAT gateway on that subnet) with `reverse_fqdn`. The forward A record must exist before the reverse FQDN is set, so this is a second reviewed apply.
- **Not eligible**: relay works unchanged. For direct-MX, the same `mailhost` image runs as `delivery`, claiming only `direct` work, on an operator-supplied host outside Azure with static IP and PTR (002-FR-049, 007-PD-03). It reaches PostgreSQL and private endpoints through a site-to-site VPN (to be revisited: it adds the gateway cost that the economy decision removed) with `sslmode=verify-full`, holds DKIM and credential keys as protected files and runs its own validating resolver. Password authentication stays disabled: the host is onboarded to Azure Arc and its system-assigned identity is mapped to `PostgresDelivery`, which needs an explicit system-assigned mode in the database authentication code. Relay dispatch and the bounce listener stay on Azure.

Container Apps cannot host direct delivery (port 25 unsupported for that platform, no controllable PTR).

### Access

- **Certificates** (007-PD-09): the platform certificate for `*.<environment>.azurecontainerapps.io`, and a free managed certificate for an optional custom API name, bound by the installer after the CNAME and `asuid` TXT records exist. A managed certificate needs the app to be reachable from the certificate authority, so it cannot be combined with IP restrictions ([documentation](https://learn.microsoft.com/en-us/azure/container-apps/custom-domains-managed-certificates), [platform issue](https://github.com/microsoft/azure-container-apps/issues/1542)); therefore the portal keeps the platform name.
- **Portal**: external ingress with [IP restrictions](https://learn.microsoft.com/en-us/azure/container-apps/ip-restrictions) (all `Allow` rules, so everything else is refused), mandatory MFA in the application.
- **API**: external ingress without restrictions; rate limits and route admission in the NGINX sidecar; API keys in the application.
- **Client address**: the platform [appends the client address](https://learn.microsoft.com/en-us/azure/container-apps/ingress-overview) as the last `X-Forwarded-For` entry. The sidecar takes only that entry and overwrites the header; the application trusts the loopback peer only (`Administration__TrustedProxyAddress`, `EmailPublicApi__TrustedProxyAddress`). This reuses the single trusted proxy contract and needs no application change.
- **Edge configuration**: Terraform renders `deploy/nginx/*.conf` (TLS listener replaced by the plain ingress port, host names, loopback backend, probe port), so route admission has one source.
- **Transport**: the application listens with TLS on 8443 using an internal certificate; the sidecar verifies it. The hop from the managed ingress to the sidecar stays inside the environment and is not encrypted (**Proposed default (review)**; peer encryption of the environment is not enabled).

### Identities and secrets

| Identity | Attached to | Rights |
|---|---|---|
| one per database capability | the workloads that use it | one SQL role |
| `owner` | prepare, migrate and grant jobs | database schema owner; reads the initial password secret |
| `admin` | prepare job | Entra administrator of the server |
| `seed` | seed job | Key Vault Secrets Officer |
| `portal`, `api`, `dispatch` secret readers | one workload each | named secrets only |
| `keyring` | portal | the key ring container and wrapping key only |
| `dns-apply` | portal, only when zones are listed | DNS Zone Contributor on those zones |
| `pull` | all workloads and jobs | `AcrPull` |

The seed job creates what is missing: three encryption keys, the internal CA and backend certificate. It never replaces an encryption key. The operator chooses the initial password; the installer writes it once through the management API. The Data Protection RSA key is created by an ARM deployment (idempotent, no data-plane access). No value passes through Terraform or a command line.

### Deployment sequence

```text
python3 tools/azure/install.py my-installation.tfvars.json
```

1. Check the settings, the signed-in subscription and register resource providers.
2. Terraform foundation, keeping the release that already runs.
3. Write the initial administrator password if absent.
4. Build the images of the checked-out commit in the registry (or with local Docker); pin digests.
5. Terraform jobs; run `seed`, `db-prepare`, `db-migrate`, `db-grant`. A failure stops before any application changes.
6. Terraform applications with the digests and the pinned secret versions.
7. Bind the custom API name with a managed certificate; check that the public API answers; print URLs.

Every step can be rerun. An update replaces the database schema while the old revision still runs, so it needs a maintenance window (007-PD-11).

### Migration and provisioning

Same grant files everywhere: `deploy/database/roles/*.sql`, applied by `deploy/database/provision.sh` locally and by the `db-grant` job on Azure with the same statements.

1. Terraform creates the database. The `db-prepare` job creates missing Entra principal mappings (`pgaadauth_create_principal_with_oid` in `postgres`), checks that existing ones have the same object ID, and ensures schema `rystem` owned by the owner role.
2. The migration job runs the application with `Administration__InitializeOnly=true` as the owner; the initial password comes from a vault secret on first installation only.
3. The `db-grant` job applies the exact grants in one transaction, run by the schema owner, after revoking previous ones.
4. Every workload verifies its privileges at startup with the existing guards.

Because provisioning both precedes (schema ownership) and follows (grants) migration, the job has two explicit modes. Local Compose uses password mode with SCRAM verifiers. `tools/azure/prepare_sql_principals.py` keeps the role-name mapping as the single source.

### Optional mail server (007-PD-20)

`infra/azure/install/mail.tf` adds, only with `mail_server`, a subnet with its security group, a static public IP, a `Standard_B2as_v2` VM, a `mail-content` container identity and a vault reader identity, and renders a Compose file, the resolver configuration and nonsecret settings. `infra/azure/install/vm/mail.sh` is the only code on the server: `deploy`, `prepare` (before every start: remove leftover containers, read the keys into memory, buffer folders, firewall), `certificates` (certbot deploy hook) and `stop`. `tools/azure/install.py` stops the hosts before the database jobs, deploys after the applications through `az vm run-command`, checks the last line of the output, sets the reverse DNS once the name resolves, and removes the server only with `--remove-mail-server`. Database logins are Entra tokens of one identity per capability; the grant job applies the grant files of the mail roles.

The bounce host is the full `mx` role. The section below is the earlier GM-B design; where it differs, this one applies.

### Mail VM (GM-B only)

Ubuntu LTS defined in Terraform, no inbound public access until bounce reception is enabled, patching enabled. Cloud-init installs Docker and systemd units without secrets. Runs Unbound and the `mailhost` image as `delivery` with the delivery identities, pinned vault secrets and a stop timeout longer than the drain deadline. A single VM is a single point of failure for delivery: queued mail waits, nothing is lost; recovery is redeploy.

**Bounce-only listener (GM-B)**: the `mx` role of feature 004 (phases 1, 2 and 6) for the return-path domain only, on the mail VM, with a static public IP and inbound TCP 25, also when `delivery` runs outside Azure. It has no mailboxes, object storage or ClamAV. Chain and key are delivered from Key Vault as protected files and served by 006's `FileCertificateSource` (`Certificates:Hosts` with usage `Mx`); replacing the files needs no restart. The installation report lists the bounce host MX and address records. 004 must support this mode in production without a mailbox read path.

### Observability, backup, upgrade

- Alerts from platform metrics (ingress, database, Container Apps restarts and job failures), plus queue age and failures. The installation keeps container logs 30 days with a daily cap; the application logs no secrets or payloads.
- Backup: database point-in-time restore (35 days), vault soft delete and purge protection, key-ring blob versioning. No geo-redundancy in the MVP.
- Restore into an isolated environment with workers disabled and outbound mail blocked by NSG; reconcile uncertain handoffs before enabling.
- Upgrade: record restore point, scale workers and API to zero, stop delivery, migrate, provision, verify, start. Image-only rollback through `tools/azure/release_rollback.py`; a database restore after accepting messages loses them and needs explicit approval.

### Development and test stack

`deploy/compose.stack.yml`: PostgreSQL, provisioning and migration one-shots, `web`, workers, resolver and a synthetic TLS relay, with per-checkout generated secrets and loopback ports. It grows with features (MailHost roles, SeaweedFS S3, ClamAV with explicit size limits and `AlertExceedsMax`, telemetry, Postfix and DNS test peers). The existing `compose.yml` overlays stay unchanged.

### Later targets

**Remaining mail roles on Azure**: `mx`, `submission`, `imap` need public TCP 25/465/587/993 with preserved client IP (Standard Load Balancer in front of mail VMs, or AKS), object storage through a Blob adapter of `IContentStore`, ClamAV and more capacity. Decided when features 004, 008 and 009 are ready.

**Kubernetes** (007-PD-13): one Helm chart, chosen over Kustomize and static manifests for input validation and per-role parameters without duplication. Services of type `LoadBalancer` with TCP passthrough and no Ingress controller (Ingress NGINX was retired in March 2026); `externalTrafficPolicy: Local` or PROXY v2; health port probes; drain with `preStop` and grace period; default-deny network policies with port 25 egress only for `delivery`; secrets copied by an init container because secret volumes use symbolic links and the host checks require regular files with exact modes; external database and object store; dedicated egress node pool.

The owner decision of 2026-12-26 makes this the Azure installation ([ADR 0274](../../adr/0274-azure-kubernetes-installation-and-scaling.md)), on AKS with workload identity, and composable: presets for node pools, replicas, autoscaling, database, SLA tier, zones, mail roles and direct delivery, each field overridable and validated together. The application side (schema 70), the chart, the AKS Terraform and the installer are done. What they provide:

- Probes: web `/api/health` (liveness) and `/api/ready`; mx, imap, submission and delivery `/health/live` and `/health/ready` on 8081 (`ASPNETCORE_URLS=http://0.0.0.0:8081` for delivery).
- `terminationGracePeriodSeconds` of at least the `preStop` sleep plus the drain time plus 30 s.
- One shared Data Protection key ring, initialized before the portal has a second replica; migrations and grants as a job before the replicas.
- Scaling: CPU for web; `GET /metrics/scaling` for delivery and dispatch (due units, the same figure from every pod) and for mx, imap and submission (connections per pod, to be summed).
- Connections: `replicas × Σ pool sizes`, plus one notification connection per IMAP pod, within `max_connections`, counting surge pods of a rolling update. LISTEN does not work through transaction pooling.
- Delivery: a NAT gateway with exactly one public IPv4 address and PTR for its nodes, port 25 egress only from delivery pods.

**AWS**: EKS, NLB, NAT gateway Elastic IPs, RDS, S3, port 25 and reverse DNS requests. The current S3 configuration accepts only static keys.

**Google Cloud**: GKE plus `delivery` on VMs with reserved addresses because PTR exists only on VM interfaces. Cloud Storage documents `x-goog-if-generation-match` for create-only writes and third parties report that S3-style `If-None-Match` is not enforced, so a native adapter is required.

### Webhook sender (after MVP)

Feature 003 keeps the event outbox and polling in the MVP and ships webhooks later. Its `WebhookDispatchHostedService` becomes a Container Apps worker in `email-workers.tf` (runtime profile `Webhooks`, 007-PD-17): no ingress, its own identity and `PostgresWebhookDispatch` role, and a Key Vault slot for the webhook secret key, also readable by the administration app. It needs outbound HTTPS on 443 and 8443 and no static address; destination safety is enforced by 003 in the application. Local Compose and the Helm chart run it as one more worker.

### MailHost host contract

Referenced by features 004 and 009; applies to every target.

| Role (`MailHost:Role`) | Published port | Container port |
|---|---|---|
| `mx` | 25 | 2525 |
| `submission` | 587 (STARTTLS), 465 (implicit TLS) | 5870, 4650 |
| `imap` | 993 | 9930 |
| `delivery` | none | none |

- Disabled unless explicitly enabled; non-root, so containers never bind ports below 1024.
- Private health port 8081 with `/health/live` and `/health/ready`, never published publicly, and a self-probe command for container health checks. With `Scaling:MetricsEnabled`, `/metrics/scaling` on the same port.
- `MailHost:ProxyProtocol:Mode` is `Off` or `Required`; headers are honoured only from `MailHost:ProxyProtocol:TrustedPeers`. When off, the TCP peer is the client address.
- On termination: fail readiness, stop accepting or claiming, finish within the drain deadline (007-PD-16); unfinished fenced delivery attempts become `uncertain`.
- Managed-identity database connections, pinned vault secrets or protected key files, per-role privilege verification.
- `delivery` additionally takes configurable EHLO, public and local addresses and uses capability `PostgresDelivery`, which 007 adds to the grant files and Terraform capability list.

### Dependencies on other features

| Stage | Needs |
|---|---|
| GM-A relay | Current code, this plan and 006-US-01 (only the served-expiry view needs application work) |
| GM-B direct-MX | 002 (`MailHost` and `mailhost` image stage, delivery, pools, preflight), 003 event outbox, 004 bounce-only listener, 006-US-02 operator certificate files |
| Later roles | 001 content store and scanner, 004, 008, 009, 006 |

## Project Structure

```text
infra/azure/install/{*.tf,tests/install.tftest.hcl}
infra/azure/images/{portal,api-edge,resolver,database,seed}.Dockerfile and their scripts
tools/azure/{install.py,seed_secrets.py,test_*.py}
deploy/{Dockerfile,nginx/*.conf,database/roles/*.sql}   (shared with the local stack)
deploy/mail-vm/, deploy/external-delivery/              (GM-B)
deploy/helm/rystem-mail/, infra/{aws,gcp}/              (after MVP)
docs/{azure-install,azure-operations}.md
```

**Structure Decision**: A second Azure root for the installation, so the reviewed acceptance root keeps its internal topology and tests.

## Risks and Rollback

- The portal is on a public address: the allow list, MFA and rate limits are the barriers. A dynamic operator address locks the operator out until the list is applied again.
- No web application firewall in front of the API.
- One replica per workload and one Burstable database: a restart or platform update interrupts service briefly.
- Local Terraform state: losing it means importing resources by hand.
- The portal host name is the platform name; a custom portal name would need a certificate other than a managed one.
- Exact schema-version guards make each schema upgrade an outage.
- A missing grant stops a role at startup; provisioning tests run for every schema change.
- The subscription type decides the direct-MX design (GM-B).
- A wrong proxy trust rule lets callers evade or poison rate limits.
- Changing resource names or addresses can replace protected resources; review every plan.
- Rollback never removes destruction guards, widens public access or replays uncertain handoffs.

## Complexity Tracking

| Exception | Reason | Simpler alternative rejected because |
|---|---|---|
| NGINX sidecar behind the managed ingress | Strict route admission, rate limits and a trustworthy client address. | Exposing the application directly loses them. |
| Jobs inside the network | Vault and database have no public data plane. | Opening them to install from a workstation weakens the data tier. |
| Mail VM beside Container Apps (GM-B) | Direct-MX needs port 25, a static address and PTR. | Container Apps provides none of these. |
