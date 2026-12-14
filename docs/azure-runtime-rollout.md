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
