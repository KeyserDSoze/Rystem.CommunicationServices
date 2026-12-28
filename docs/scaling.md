# Running several replicas

Every role can run as several copies behind a load balancer, and copies can be added or removed at any time. One copy of each remains a complete installation. Design and limits: [ADR 0274](../adr/0274-azure-kubernetes-installation-and-scaling.md). On Azure the chart and installer apply everything below (see [install on Azure](azure-install.md#scaling-and-spending-cap)); this page is for other environments and for understanding the figures. Nothing has run on AKS yet.

Settings are shown as configuration keys; as environment variables `:` is written `__`.

## What replicas must share

- The same PostgreSQL database and, for stored mail, the same Blob container (or one folder mounted by every pod with `ContentStorage:Mode=Local`).
- One Data Protection key ring for the portal (`DataProtection:Mode`), initialized before a second replica starts. On Kubernetes, Production refuses to start without it.
- The same keys: DKIM, content, relay and DNS credential wrapping keys, certificates.
- Migrations and grants run once, as a job, before the replicas start.

## Probes and removal

| Role | Liveness | Readiness | Drain time (seconds) |
|---|---|---|---|
| Web (portal, API, user page, workers) | `/api/health` | `/api/ready` | `EmailOutbox:DrainSeconds` 120 (dispatch) |
| `mx` | `/health/live` | `/health/ready` | `Mx:DrainSeconds` 120 |
| `imap` | `/health/live` | `/health/ready` | `Imap:DrainSeconds` 30 |
| `submission` | `/health/live` | `/health/ready` | `Submission:DrainSeconds` 30 |
| `delivery` | `/health/live` | `/health/ready` | `EmailDelivery:DrainSeconds` 120 |

Drain times are 1 to 600. Mail hosts serve the probes on port 8081; for `delivery` set `ASPNETCORE_URLS=http://0.0.0.0:8081` so that the kubelet reaches it.

On SIGTERM a replica reports not ready, accepts and claims nothing more and finishes what is in flight. Give the platform more than that: a few seconds of `preStop` sleep (so that the load balancer stops sending connections first), plus the drain time, plus 30 seconds. Work cut off at the end of the drain time is recorded as `uncertain` when data may have left, and is never sent again by itself.

## Scaling signals

`Scaling:MetricsEnabled=true` (default off) serves `GET /metrics/scaling` in Prometheus text:

| Role | Figure | Meaning |
|---|---|---|
| `delivery`, web dispatcher | `rystem_delivery_backlog` | Units due now of the kinds this process sends. **The same from every replica: do not add them up.** |
| webhook dispatcher | `rystem_webhook_backlog` | Webhook deliveries due or being sent. **The same from every replica: do not add them up.** |
| `mx`, `imap`, `submission` | `rystem_connections_open`, `rystem_connections_maximum` | Per replica. **Add up the replicas.** |

The figures carry no organization or address, so no credential is asked for. Let only the autoscaler reach the port (network policy). Portal, API and user page scale on CPU.

With KEDA, the backlog fits the `metrics-api` scaler (`format: prometheus`). Connections need the sum over the pods of the service: KEDA 2.20 or later (`aggregateFromKubeServiceEndpoints`, `aggregationType: sum`; up to 2.19 the sum also takes in other services of the namespace, [kedacore/keda#7641](https://github.com/kedacore/keda/issues/7641)), or Prometheus with an adapter.

The web dispatcher sends `EmailOutbox:DispatchConcurrency` messages at once (default 8, 1–32), of which at most `EmailOutbox:DispatchPerOrganization` (default 2) of one organization, so that a slow relay of one does not keep the others waiting. A single organization that needs more raises it. For relay volume, run `delivery` replicas with `EmailDelivery:Kinds=platform_relay,tenant_relay` and `EmailDelivery:MaxConcurrency` (1–32), of which at most `EmailDelivery:PerOrganizationConcurrency` of one organization (default all but one). Both limits hold in each process, not across replicas.

Memory follows the messages in progress: one submitted by a mail program, up to 10 MiB, takes some 40 to 50 MiB while it is sent (measured with 8 at once: about 350 MiB above the idle process with a 576 MiB heap limit, 600 MiB without one). The chart gives the dispatcher 1536 MiB; raise it, or the delivery host's, together with the concurrency. Files sent with the API are spooled to disk and do not count.

## Database connections

Each capability has its own pool in each process:

| Process | Pools |
|---|---|
| API (`EmailApi`) | 7 |
| Dispatch | 4 |
| DNS refresh, retention | 3 each |
| Webhook dispatch | 3 |
| Portal (`Administration`) | 2, plus DNS provisioning and mail maintenance when on |
| User page (`MailUser`) | 1 |
| `mx` | 1 (FeedbackOnly), 2 (Full) |
| `imap` | 2, plus 1 notification connection |
| `submission`, `delivery` | 2 each |

A pool holds at most 10 connections unless configured. In order of precedence: `DatabasePools:Capabilities:<name>` (for example `DatabasePools:Capabilities:PostgresOutboxWorker`), `Maximum Pool Size` in the connection string, `DatabasePools:DefaultMaximumSize`, 10. Sizes are 1 to 200.

The worst case is the sum over the processes of `maximum replicas × pools × size`, plus one per IMAP replica, plus the replicas added during a rolling update, plus migration jobs and operators. It must stay below `max_connections`. The default alone does not guarantee that: for a small server use sizes of 3 to 5 and limit the replicas. The chart computes this and refuses replica limits that do not fit. `ALTER ROLE <login> CONNECTION LIMIT <n>` is an optional last barrier for one capability; a replica over it gets errors rather than a connection.

`LISTEN` does not work through a pooler in transaction mode.

## Azure identities on AKS

The default, `AzureIdentity:Mode=ManagedIdentity`, asks the machine for tokens. On AKS set `AzureIdentity:Mode=WorkloadIdentity` on every process: the workload identity webhook provides `AZURE_TENANT_ID` and `AZURE_FEDERATED_TOKEN_FILE` (or set `AzureIdentity:TenantId` and `AzureIdentity:FederatedTokenFile`). The client ID settings stay as they are, one user-assigned identity per capability, each with a federated credential for the pod's service account. Storage needs a client ID here: a pod has no system-assigned identity.

## Delivery behind a NAT gateway

- `EmailDelivery:TranslatedEgress=true`, without `EmailDelivery:LocalAddresses`, with `EmailDelivery:EgressCheckUrl`.
- In the portal, the sending address has local address `0.0.0.0` and the gateway's public address.
- The gateway must have exactly one public IPv4 address for these nodes, with reverse DNS matching the EHLO name. With more than one, the egress check fails on whichever replica sees the other one.
- Each replica runs its own checks. One that fails takes no direct mail while another live one has passed.
- Leave `EmailDelivery:NodeName` empty so that every pod has its own name. Hosts and their checks are forgotten after a week.

## What multiplies with the replicas

Connections per source, account and node, the public API's 32 concurrent requests, submission's message and upload budgets and the NGINX rate limits apply to each replica. Sign-in and API throttles, tenant quotas and direct-delivery limits are in the database and do not.

## Single copy

- Delivery status notifications received through the local Postfix socket.
- Content in a local folder that is not mounted by every pod.
