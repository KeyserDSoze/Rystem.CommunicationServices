# Implementation Plan: Deployment targets

**Branch**: `main` | **Feature Directory**: `specs/007-deployment` | **Date**: 2026-12-24 | **Spec**: [spec.md](./spec.md)

## Summary

Turn the existing Azure acceptance foundation into an installable MVP: private runner, one deployment command, migration and provisioning jobs, Key Vault seeding, a public API gateway, a private portal and a mail VM for delivery. Deliver relay sending first (current code), then direct-MX when features 002 and bounce reception exist. Docker Compose stays as the development and test environment. Kubernetes, AWS and Google Cloud follow.

## Technical Context

**Language/Version**: .NET 11; SDK selected by `global.json`; Python 3 for tools and tests; Bash for jobs
**Primary Dependencies**: Terraform (CI pins 1.12.2, AzureRM 4.x), Azure Container Apps, PostgreSQL Flexible Server, Key Vault, ACR, Application Gateway, VPN Gateway, Linux VM, Unbound, NGINX
**Storage**: PostgreSQL; Blob for the key ring (message content storage only when attachments arrive)
**Testing**: `terraform test` with mocked providers, Python `unittest`, xUnit with real PostgreSQL, Compose end-to-end, dedicated-subscription acceptance
**Target Platform**: Azure; Docker for development; later Kubernetes, AWS, Google Cloud
**Project Type**: Modular monolith with web API, workers and mail host
**Performance/Scale**: Placeholders in the specification; NEEDS CLARIFICATION (OQ-012)
**Constraints**: Private by default, managed identities, no secrets in state inputs or logs, exact schema-version guards, no automatic apply

## Constitution Check

- [x] Domain boundaries are preserved: host configuration, infrastructure adapters and deployment code only.
- [x] Test-first static, integration and acceptance coverage is planned.
- [x] Least privilege, deny-by-default network and private administration are covered.
- [x] Secret custody, payload privacy and recovery are addressed.
- [x] Uncertain handoffs, upgrade, rollback and per-gate evidence are explicit.
- [x] ADRs and operations documentation are tasks.

## Design and Research

### Azure MVP topology

```text
Internet ─TLS─> Application Gateway (WAF) ─TLS─> API app [NGINX sidecar + application]
Operator ─VPN─> VNet ─TLS─> portal app ─TLS─> administration app
Container Apps: administration, portal, API, dns-refresh, retention, dispatch (until retired)
Mail VM: resolver, delivery ──587/465──> relay
                            └─25──> recipient MX        (static public IP + PTR)
  (not eligible for port 25: direct delivery runs on an external host over VPN)
Private: PostgreSQL, Key Vault, Blob (key ring), ACR
Runner VM: terraform, image build, secret seeding, job control
```

Existing Container Apps resources are promoted to operational settings at their current Terraform addresses where possible, instead of adding parallel apps. An example `mvp.tfvars` selects exactly the MVP set; other options stay off.

### Subscription decision

The operator declares the subscription type; the declaration is confirmed by a connectivity test from the mail VM. No reliable offline test is assumed.

- **Eligible (Enterprise Agreement, MCA-E, or approved Dev/Test exemption)**: the mail VM has a Standard static public IP on its network interface (no NAT gateway on that subnet) with `reverse_fqdn`. The forward A record must exist before the reverse FQDN is set, so this is a second reviewed apply.
- **Not eligible**: relay works unchanged. For direct-MX, the same `mailhost` image runs as `delivery`, claiming only `direct` work, on an operator-supplied host outside Azure with static IP and PTR (002-FR-049, 007-PD-03). It reaches PostgreSQL and private endpoints through a site-to-site VPN with `sslmode=verify-full`, holds DKIM and credential keys as protected files and runs its own validating resolver. Password authentication stays disabled: the host is onboarded to Azure Arc and its system-assigned identity is mapped to `PostgresDelivery`, which needs an explicit system-assigned mode in the database authentication code. Relay dispatch and the bounce listener stay on Azure.

Container Apps cannot host direct delivery (port 25 unsupported for that platform, no controllable PTR).

### Access

- **Certificates** (007-PD-09, consistent with 006): Application Gateway and Container Apps with Key Vault certificates; no Microsoft free managed certificates. The gateway uses a user-assigned identity with read access to its one certificate secret and an unversioned secret reference; it checks for new versions every four hours ([documentation](https://learn.microsoft.com/en-us/azure/application-gateway/key-vault-certs)). The private vault needs the `privatelink.vaultcore.azure.net` zone linked to the VNet. Portal, backend and bounce listener keep pinned versions and reviewed rotation. Feature 006 adds `web-certificates.tf` and the served-expiry view.
- **Public API**: Application Gateway WAF v2 in a new subnet; public certificate from Key Vault; only the API hostname; backend HTTPS to the API app with the private CA as trusted root and the API hostname as host header; a local health location added to the edge configuration.
- **Client address**: today every caller behind a proxy shares one source bucket. The gateway rewrites `X-Forwarded-For` to the client address without port; the sidecar takes only the last hop, only from the gateway path, and overwrites the header; the application trusts the loopback peer (`EmailPublicApi__TrustedProxyAddress`). NSGs restrict who can reach the API app. This reuses the existing single trusted proxy contract. Tests cover spoofed headers.
- **Portal**: VNet-only ingress (`private_edge_access = ["admin"]`), reached through point-to-site VPN. Private name resolution for VPN clients is a documented hosts entry until a private resolver endpoint is justified. An operator IP allow list on a public listener is the alternative if the VPN is refused.

### Identities and secrets

| Identity | Attached to | Rights |
|---|---|---|
| database capability (existing, plus `PostgresDelivery`) | its workload | one SQL role |
| `db-owner` (new) | migration job | schema owner, not superuser |
| `db-admin` (new) | provisioning job | Entra administrator of the server |
| secret readers (existing pattern) | one workload each | named secrets only |
| gateway (new) | Application Gateway | its certificate secret only |
| bounce certificate reader (new) | mail VM | listener chain and key secrets only |
| pull (existing) | all workloads and mail VM | `AcrPull` |

The seeding tool runs on the runner: it creates missing secrets only (DKIM wrapping key, relay credential key, internal CA and backend/edge certificates, initial administrator password) with expiry dates, imports operator certificates and relay password from protected files, and creates the Data Protection RSA key (needs a key-creation role that the current secrets officer role does not give). Values never pass through Terraform or command arguments. The operator reads the initial password from the vault.

Code needed: a `RelayCredentialKey` slot (feature 002) and a DKIM-only reader for the administration app; key slots and managed-identity database authentication must be usable by MailHost, so they move to a shared location.

### Deployment sequence

```text
python3 tools/azure/deploy.py <environment.json>
```

Bootstrap, once per environment: `infra/azure/bootstrap` creates the state account and runner VM (no public IP); its own state handling is documented.

1. Validate configuration, subscription, quotas and provider registrations.
2. Terraform foundation (plan shown; apply needs confirmation).
3. Build and push images from the checked-out revision; record digests. The portal is built from a committed lockfile and passed through the existing manifest and context tools.
4. Seed missing secrets.
5. Run the migration job, then the provisioning job, then verification.
6. Terraform workloads with the recorded digests and secret versions.
7. Probe private readiness and public negative routes; print a redacted report with DNS records still to publish and direct-MX availability.

Every step checks its own result and can be rerun. The existing release inventory and rollback review tools are fed from the recorded release.

### Migration and provisioning

Same grant files everywhere: `deploy/database/roles/*.sql`, applied by `deploy/database/provision.sh`.

1. Terraform creates the database. The provisioning job creates missing Entra principal mappings (`pgaadauth_create_principal_with_oid` in `postgres`), checks that existing ones have the same object ID, and ensures schema `rystem` owned by the owner role.
2. The migration job runs the application with `Administration__InitializeOnly=true` as the owner; the initial password comes from a vault secret on first installation only.
3. Provisioning applies exact grants in one transaction for enabled capabilities and revokes unknown ones.
4. Verification runs `--verify-restored-database` and the MailHost equivalent.

Because provisioning both precedes (schema ownership) and follows (grants) migration, the job has two explicit modes. Local Compose uses password mode with SCRAM verifiers. `tools/azure/prepare_sql_principals.py` keeps the role-name mapping as the single source.

### Mail VM

Ubuntu LTS defined in Terraform, no inbound public access until bounce reception is enabled, patching enabled. Cloud-init installs Docker and systemd units without secrets. Runs Unbound (private address, reachable from workload subnets on port 53) and, from GM-B, the `mailhost` image as `delivery` with the delivery identities, pinned vault secrets and a stop timeout longer than the drain deadline. A single VM is a single point of failure for delivery and resolution: queued mail waits, nothing is lost; recovery is redeploy.

**Bounce-only listener (GM-B)**: the `mx` role of feature 004 (phases 1, 2 and 6) for the return-path domain only, on the mail VM, with a static public IP and inbound TCP 25, also when `delivery` runs outside Azure. It has no mailboxes, object storage or ClamAV. Chain and key are delivered from Key Vault as protected files and served by 006's `FileCertificateSource` (`Certificates:Hosts` with usage `Mx`); replacing the files needs no restart. The installation report lists the bounce host MX and address records. 004 must support this mode in production without a mailbox read path.

### Observability, backup, upgrade

- Alerts from platform metrics (gateway, database, Container Apps restarts, VM), plus queue age and failures; redacted platform logs to the existing private workspace after review. Current configuration exports no logs.
- Backup: database point-in-time restore (35 days), vault soft delete and purge protection, key-ring blob versioning. No geo-redundancy in the MVP.
- Restore into an isolated environment with workers disabled and outbound mail blocked by NSG; reconcile uncertain handoffs before enabling.
- Upgrade: record restore point, scale workers and API to zero, stop delivery, migrate, provision, verify, start. Image-only rollback through `tools/azure/release_rollback.py`; a database restore after accepting messages loses them and needs explicit approval.

### Development and test stack

`deploy/compose.stack.yml`: PostgreSQL, provisioning and migration one-shots, `web`, workers, resolver and a synthetic TLS relay, with per-checkout generated secrets and loopback ports. It grows with features (MailHost roles, SeaweedFS S3, ClamAV with explicit size limits and `AlertExceedsMax`, telemetry, Postfix and DNS test peers). The existing `compose.yml` overlays stay unchanged.

### Later targets

**Remaining mail roles on Azure**: `mx`, `submission`, `imap` need public TCP 25/465/587/993 with preserved client IP (Standard Load Balancer in front of mail VMs, or AKS), object storage through a Blob adapter of `IContentStore`, ClamAV and more capacity. Decided when features 004, 008 and 009 are ready.

**Kubernetes** (007-PD-13): one Helm chart, chosen over Kustomize and static manifests for input validation and per-role parameters without duplication. Services of type `LoadBalancer` with TCP passthrough and no Ingress controller (Ingress NGINX was retired in March 2026); `externalTrafficPolicy: Local` or PROXY v2; health port probes; drain with `preStop` and grace period; default-deny network policies with port 25 egress only for `delivery`; secrets copied by an init container because secret volumes use symbolic links and the host checks require regular files with exact modes; external database and object store; dedicated egress node pool.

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
- Private health port 8081 with `/health/live` and `/health/ready`, never published publicly, and a self-probe command for container health checks.
- `MailHost:ProxyProtocol:Mode` is `Off` or `Required`; headers are honoured only from `MailHost:ProxyProtocol:TrustedPeers`. When off, the TCP peer is the client address.
- On termination: fail readiness, stop accepting or claiming, finish within the drain deadline (007-PD-16); unfinished fenced delivery attempts become `uncertain`.
- Managed-identity database connections, pinned vault secrets or protected key files, per-role privilege verification.
- `delivery` additionally takes configurable EHLO, public and local addresses and uses capability `PostgresDelivery`, which 007 adds to the grant files and Terraform capability list.

### Dependencies on other features

| Stage | Needs |
|---|---|
| GM-A relay | Current code, this plan and 006-US-01 |
| GM-B direct-MX | 002 (`MailHost` and `mailhost` image stage, delivery, pools, preflight), 003 event outbox, 004 bounce-only listener, 006-US-02 operator certificate files |
| Later roles | 001 content store and scanner, 004, 008, 009, 006 |

## Project Structure

```text
infra/azure/bootstrap/{*.tf,tests/}
infra/azure/network/{gateway.tf,web-certificates.tf,vpn.tf,mail-vm.tf,resolver.tf,database-jobs.tf,alerts.tf,mvp.tfvars.example,tests/*.tftest.hcl}
tools/azure/{deploy.py,seed_secrets.py,prepare_sql_principals.py,release_rollback.py,test_*.py}
deploy/{Dockerfile,portal.Dockerfile,compose.stack.yml}
deploy/database/{Dockerfile,provision.sh,roles/*.sql}
deploy/nginx/{email-proxy.conf,nginx.conf}
deploy/mail-vm/{cloud-init.yaml,*.service}
deploy/external-delivery/{compose.yml,README.md}
deploy/helm/rystem-mail/        (after MVP)
infra/{aws,gcp}/                (after MVP)
tests/backend/Applications.Tests/DeploymentRoleProvisioningTests.cs
docs/{azure-installation,azure-operations}.md
```

**Structure Decision**: The existing single Azure root stays; bootstrap is separate because it must exist before remote state.

## Risks and Rollback

- The subscription type decides the direct-MX design; a later subscription change can block port 25.
- An external delivery host holds DKIM and credential keys outside the vault and depends on the VPN.
- Azure address ranges may have poor reputation; warm-up and blocklist work is operational, and relay stays available.
- Fixed monthly cost (gateway, VPN, Premium registry, general-purpose database, VMs) may exceed MVP expectations.
- Exact schema-version guards make each schema upgrade an outage.
- A missing grant stops a role at startup; provisioning tests run for every schema change.
- Single mail VM and resolver: delivery and domain verification stop if it fails.
- The gateway disables its HTTPS listener if it cannot read its certificate; alert on it. A bad renewed version is picked up automatically.
- A wrong proxy trust rule lets callers evade or poison rate limits.
- Changing resource names or addresses can replace protected resources; review every plan.
- Rollback never removes destruction guards, widens public access or replays uncertain handoffs.

## Complexity Tracking

| Exception | Reason | Simpler alternative rejected because |
|---|---|---|
| Mail VM beside Container Apps | Direct-MX needs port 25, a static address and PTR. | Container Apps provides none of these. |
| Private runner VM | Registry, vault, database and state have no public data plane. | Opening them to deploy from a workstation weakens the foundation. |
| Application Gateway plus NGINX sidecar | Public entry, WAF and strict route admission with trustworthy client address. | Exposing the app directly loses both. |
