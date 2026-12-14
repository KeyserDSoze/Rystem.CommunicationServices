# Azure runtime rollout gates

Issue #216, ADR 0187. These are review gates, not a deployment command or evidence of acceptance. No cloud environment has been created by the development batches.

| Stage | Required evidence | Do not proceed when |
|---|---|---|
| 0. Source and supply chain | Reviewed Git revision, passing .NET/frontend/Terraform CI, provider and dependency locks, reviewed image digest | Any build, provider schema or tests are unverified |
| 1. Private foundation | Approved subscription/tenant, protected state and reviewed plan, private DNS/endpoint routing, network and cost review | Public data access, wrong tenant or unknown address overlap |
| 2. Registry health-only workload | Approved private image publication, pull identity, actual platform probes, no ingress | Pull fails or unexpected identity/credentials/ingress are present |
| 3. SQL principals | Independent identity object validation, reviewed generated SQL, exact schema grants, offline migration and bootstrap with separate owner | Existing role conflict, excess grant or wrong role identity |
| 4. Runtime access | Individual secret-scope RBAC, pinned versions and expiry; container-scoped artifact role and conditional-write acceptance | Vault-wide permissions, unreviewed versions or cross-container access |
| 5. Serving workload | Reviewed TLS architecture, private key persistence, mapped identities and capability config, DNS, approved ingress, healthy backend and session tests | Shared owner credentials, unverified TLS, incomplete role checks or public admin routes |
| 6. Email and telemetry | Private DNS, authenticated SMTP, delivery/feedback acceptance, bounded redacted telemetry and private Monitor | Unverified relay, public secrets, message data in telemetry |
| 7. Recovery and rollout | Backup/restore drills, previous image and key generations preserved, rollback decision and operator approval | No recovery proof or incompatible schema change |

The existing Terraform health application intentionally attaches only the pull identity even if all optional data services and runtime identities have been provisioned. The serving workload remains a separate future resource; no runtime attachment is implicit. Multiple identities attached to one process do not isolate a compromised process. Keep separate service boundaries under review.

Before serving production traffic, establish Data Protection key-ring persistence and rotation for all intended replicas, actual HTTPS trust to Kestrel (or an independently reviewed trusted TLS boundary), distinct private administrative and public email ingress with exact route admission, restricted egress, and secure operator access. The current health-only app is not a proxy or email service. No deployment, token refresh, storage, vault or SQL acceptance was performed in this increment.

Rollback must preserve key rings and encrypted artifact/DB recovery state. Never remove a destruction guard, revoke a still-required identity, weaken verification or open a private service to get past a failing test. Review resource replacement and role changes independently.

## Additional gates after #217–#221

After the registry health-only acceptance, independently provision the dedicated RSA wrapping key, scoped key-ring permissions, private SQL principals and trusted DNSSEC resolver. Preserve old key versions and back up the ring. The optional database-ready workload is still isolated: no ingress, no automatic SQL migration, no mail and only pull/auth/tenant/ring identities. Its readiness probe checks schema version; it does not demonstrate key-ring persistence, token renewal, actual DNSSEC validation or end-user authorization. Verify these separately before enabling a serving workload. Use dedicated test identities and a nonproduction database for real acceptance. If any stage fails, keep ingress and worker activation disabled and investigate privately; do not broaden permissions. S3-compatible storage is an alternative adapter, not part of this workload, and requires separate provider acceptance.


## Private TLS portal and email review gates (#229–#232)

The new combined mock scenario provisions the previously optional foundations plus backend and portal certificate identities. It keeps both TLS apps reachable only inside the same Container Apps environment. The health-only app still has no ingress and the mail profile contract remains review-only.

- Review the independently generated static manifest, rendered NGINX configuration, source revision and final OCI digest together. Confirm the baked upstream name is the actual database acceptance app name, not the public/admin host.
- Provision separate certificate generations and verify matching private keys, exact SANs, issuing trust and version references. For the portal, verify the platform secret volume has the exact three expected filenames and readable permissions for UID 101; do not broaden access to other workloads to fix a mount error.
- Test portal/backend TLS and negative route admission from an explicitly approved private test client within the same environment. TCP platform probes establish only socket availability. Do not treat them as HTTP, TLS or authorization acceptance. No VNet/browser exposure or external DNS is configured by this root.
- Before any future serving rollout, review the private client connectivity design, trusted DNS, isolation from other apps, session/CSRF behavior and restart/recovery. Review public email admission independently; never reuse the admin ingress as a public proxy.
- Review each selected email profile against actual principal object IDs, SQL roles and exact grants. API ingress, SMTP, DKIM, DNS refresh and retention activation are independent decisions. Do not activate workers against an existing production outbox merely to validate infrastructure. Use a disposable test database and controlled SMTP sink for delivery acceptance.

No image publication, certificate provisioning, SQL execution, deployment or CI verification was performed. The mock plan cannot prove real Azure behavior, provider compatibility or private endpoint reachability.


## Split workload acceptance and rollback (#233–#237)

Seven workloads can be composed in the synthetic plan: health-only, administration/database, private portal, isolated email API, dispatch, DNS refresh and retention. The first three TLS ingress ports are internal to the same environment (backend 8443, portal 9443, API 10443); workers have no ingress. All new workloads are disabled by default. The profile contract output is review-only and is independent of actual app selection.

Proceed in a disposable nonproduction database only, after independently verifying the existing auth/tenant guards and each restricted capability role:
1. Administration and portal: verify admin routes, cookies/CSRF, wrapping key persistence and negative public email admission.
2. Email API: verify direct TLS SAN, Bearer-only admission, tenant scope, denied admin routes, idempotency, throttling and no dispatch. Use synthetic recipient and message data; a valid API request can create an outbox entry.
3. DNS refresh: verify domain and DKIM publication claim/complete using public key data, no DKIM wrapping secret. Check failure/expiry handling.
4. Dispatch: explicitly activate only with the controlled SMTP sink, separate capability roles, expected DKIM key ID/version and exact two-slot secret reader. Verify lease recovery, uncertain handoff and actual acceptance by the relay. Do not equate transport acceptance with delivery.
5. Retention: independently approve and exercise the purge schedule only on disposable data; validate recovery before deploying against retained production records.

Current guards still require auth/tenant roles in every app; route/worker isolation does not eliminate these database privileges. Existing admin acceptance app does not configure DKIM management by default; generation/activation of usable keys and coordinated wrapping key configuration are a separate prerequisite. Before public ingress, review per-app network segregation and stable trusted proxy behavior. No public endpoint or DSN collector deployment is created here.

For rollback, stop new admission and worker activation explicitly, reconcile durable outbox leases and uncertain handoffs, preserve previous key versions and recovery artifacts, and review the previous image/configuration before restoring service. Never replay uncertain handoffs automatically or weaken authorization to restore service. An image rollback does not undo messages sent or data purged.

The combined mock plan cannot establish actual provider schema, identity, network, authorization, delivery or recovery correctness. No manual validation or deployment performed.

## Image-only rollback review (#249)

Use the strict offline [release comparison contract](azure-release-rollback.md) before considering an image-only rollback. Any metadata difference in topology, database lineage/schema, key ring, configuration hashes or secret pins blocks that path. An eligible comparison still requires approved real recovery evidence, quiescence and reconciliation; it performs no deployment.

## Nine-workload composition (#254)

The expanded synthetic plan now includes the email edge and private metrics collector alongside the prior seven workloads. The central review inventory records requested image/name/port/visibility only. Review actual identity attachments, separate TLS references, collector certificate SAN and selected publisher CA, service DNS, provider plan, all network boundaries, authenticated relay and recovery evidence before serving. No real deployment or validation was run.

## mTLS composition and rollback (#258)

The nine-workload combined mock fixture now selects managed collector mTLS with API and dispatch publishers, 25 distinct identity resource names, four scoped publisher secret grants and three collector TLS grants. All other workloads remain without publisher credentials. The release manifest supports the optional client CA and complete publisher pairs, and version differences block image-only rollback. Verify actual TLS handshake (including refusal without a client credential), independent CA issuance/custody and current pins before activation. No validation has been run.
