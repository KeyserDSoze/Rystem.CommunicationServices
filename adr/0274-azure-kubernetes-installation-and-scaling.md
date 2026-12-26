# ADR 0274 — Azure installation on Kubernetes, scaled with traffic

Status: the direction and the composability requirement are product-owner decisions of 2026-12-26; the application design below is implemented (schema 70) and tested with two instances on one database. The chart, the AKS Terraform and the installer are described in [ADR 0275](0275-aks-chart-terraform-and-installer.md). Supersedes the direction of [ADR 0264](0264-azure-relay-installation-economy-access.md) (Container Apps plus one mail VM). Nothing has run on a real Azure subscription.

## Owner requirements

- Everything on Azure Kubernetes Service (AKS), and everything must scale with traffic. AKS replaces the Container Apps and mail VM installation.
- The AKS installation must be composable: each operator chooses node sizes and counts, minimum and maximum replicas per service, autoscaling on or off, database size and high availability, cluster SLA tier and zones, mail roles and direct delivery on or off. Ready presets (economy, high availability) can be overridden field by field.

So the application assumes neither a number of replicas nor a set of roles: one replica of each stays a valid installation, and limits, pool sizes, drain times and scaling signals are settings with safe defaults that are checked at startup.

## Decision

**State lives in PostgreSQL and object storage.** Sessions, anti-forgery, sign-in and API throttles, tenant quotas, direct-delivery limits and warm-up, DNS plans, app password revocation and mail notifications (`LISTEN`/`NOTIFY`) were already shared. Workers claim with `SKIP LOCKED` and leases. No Redis: nothing needs it.

**One Data Protection key ring for all portal replicas.** A process in Production that sees `KUBERNETES_SERVICE_HOST` and serves the administration without `DataProtection:Mode` stops. A ring of a pod's own would sign people out on the other replicas and lose second factor secrets with the pod.

**Explicit workload identity.** `AzureIdentity:Mode=WorkloadIdentity` makes every Azure client (database, Blob, Key Vault, Data Protection, Azure DNS) exchange the pod's service account token for a token of the user-assigned identity it names. One identity per capability, as before; never the ambient credential chain. The default stays `ManagedIdentity`.

**Bounded database pools.** A pool holds at most 10 connections unless configured (Npgsql's own default is 100). The installer must compute `replicas × pools` against `max_connections` before it accepts a maximum number of replicas.

**Removing a replica is normal.** On SIGTERM a role reports not ready, claims or accepts nothing more and lets what is in flight finish within its drain time. Listeners and delivery drain before the health port closes. The web dispatcher no longer cancels the SMTP handoff in flight when the process stops.

**Scaling signals without infrastructure.** `Scaling:MetricsEnabled=true` publishes `GET /metrics/scaling` in Prometheus text on the health port: due delivery units (delivery and dispatch) and open connections (mx, imap, submission). Counts only, so no credential; off by default, and a network policy limits it to the autoscaler. CPU serves the rest.

**Delivery from pods.** Behind a NAT gateway a pod has no fixed address: `EmailDelivery:TranslatedEgress=true` replaces `LocalAddresses`, the sending address in the portal has local address `0.0.0.0`, and the egress check confirms the public address. The gateway must have exactly one public IPv4 address for these nodes. A replica whose address checks fail takes no direct mail while another live one can send it.

**Limits per replica stay per replica.** Connections per source, principal and node, the public API's 32 concurrent requests, message and upload budgets and the NGINX sidecar's rate limits protect one process and multiply with the replicas. Limits that protect an account or a tenant are in the database.

## Rejected

- Redis for throttles or notifications: PostgreSQL already holds them.
- Ingress NGINX (retired) and a shared NGINX in front of the applications: the trusted proxy is one exact address, so NGINX stays a sidecar.
- A metrics stack as a prerequisite for autoscaling.

## Consequences

- Open connections are a figure per pod. An autoscaler must add them up: KEDA 2.20 or later (`aggregateFromKubeServiceEndpoints` with `aggregationType: sum`; 2.19 also adds the figures of other services, ADR 0275), or Prometheus with an adapter.
- The web dispatcher sends one message at a time per replica; relay throughput scales better with `delivery` replicas.
- DSN intake over the local Postfix socket, and content storage in a local folder without a volume shared by all pods, remain single-copy.
- Database migrations stay a single job run before the replicas start.
- Nothing has run on an AKS cluster or Azure subscription.
