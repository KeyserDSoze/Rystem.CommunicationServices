# Azure deployment foundation

To install the platform, follow [install on Azure](azure-install.md) (root `infra/azure/aks`). This page describes the separate acceptance foundation in `infra/azure/network`, which is not installable as a product.

Issue #199, ADR 0170. The first Terraform root is `infra/azure/network`. It defines only the resource group, VNet, delegated workload subnets, reserved private endpoint subnet and linked private PostgreSQL DNS zone. No workload, secret, public IP, ingress, egress control, database or live infrastructure has been provisioned.

Inputs: explicit subscription ID, region, short deployment prefix, and unused canonical 10/8 /20 chosen by the network operator. The /24 subnets at offsets 0, 1 and 2 are reserved for Container Apps workload profiles, PostgreSQL flexible server VNet integration and private endpoints. Confirm no conflict with peered networks or on-prem routes. The separate public email and private administrative ingress architecture must be enforced by future workload/network resources; a VNet alone is not isolation.

Local validation without Azure credentials: `terraform init -backend=false -input=false`, `terraform validate`, `terraform test` in the network root. Tests use mock providers and plan only. The workflow never logs into Azure or applies. Provider lock candidate is uploaded for independent review; commit a reviewed lock and pin the CI supply chain before release. Do not apply this scaffold; first establish protected remote state with access/locking controls, provider registrations, permissions, approved naming/location/cost, private connectivity and explicit plan review. Keep credentials and state out of the repository. Managed database, registry, Key Vault, Blob, observability and workload layers, App Service alternative and authenticated relay are separate increments.

Reference: [Container Apps VNet integration](https://learn.microsoft.com/en-us/azure/container-apps/vnet-custom), [PostgreSQL private networking](https://learn.microsoft.com/en-us/azure/postgresql/network/concepts-networking-private), [Terraform mock providers](https://developer.hashicorp.com/terraform/language/tests/mocking).

## Optional private PostgreSQL (#200)

Set the nullable `postgres` object only after plan review. PostgreSQL 17 uses the delegated subnet and private DNS, no public access, an existing Entra administrator group and no password authentication. Explicit general-purpose SKU and storage; 35-day backups, auto-grow and prevent_destroy on server/database. No HA or geo-redundant backup in this increment. Native backup retention does not replace restore drills. The application cannot yet use this configuration as-is: implement renewable Entra authentication for Npgsql and the existing separate runtime roles, verify TLS, and initialize offline. Never assign the administrator group to the serving workload. No cloud apply or validation yet. See ADR 0171.

## Optional private vault and identities (#201)

`vault` accepts an existing tenant and secret-operator group ID, plus a globally unique name. Private endpoint and DNS link, RBAC, default-deny network, no trusted service bypass, purge protection and 90-day soft delete. No secret data in Terraform. `enable_workload_identities` creates distinct pull and runtime identities, with no secret or database grants. Provision secret values separately on an authorized private operator host; future secret references must grant only the needed scope and keep migration/bootstrap secrets separate. Provider minimum AzureRM 4.70; reviewed lock, plan and real connectivity remain pending. See ADR 0172.

## Optional private registry (#202)

Set `registry_name` and enable workload identities. Dedicated Premium ACR, private endpoint/DNS and no public access, anonymous pull or registry admin. The pull identity receives only AcrPull at this dedicated registry scope (legacy registry RBAC); runtime identity receives no registry grant. ARM audience authentication remains enabled for Container Apps pull. No push grant, image publication or private build runner is configured. Premium pricing and actual private login/data endpoint reachability require review. Use independently approved digest-pinned images; do not make registry public to work around connectivity. See ADR 0173.

## Optional private Blob Storage (#203)

Set `blob_storage` with a globally unique name and LRS/ZRS choice. StorageV2, private blob endpoint/DNS, minimum TLS 1.2, no public/anonymous/shared-key access, OAuth and no cross-tenant replication. Versioning and 30-day blob/container soft-delete retention. No containers, runtime grants or data migration. Review storage adapter and private data-plane operator access, then provision scoped containers separately. Terraform state can contain provider-computed account keys despite disabled shared-key authorization; protect state and never log it. Versioning/soft delete are not independent backup or deletion compliance. Validate provider behavior, costs and region support; see ADR 0174.

## Optional internal Container Apps and monitoring (#204)

Enable `enable_container_apps_environment` for an internal load-balanced Consumption workload-profile environment in the delegated subnet, private DNS and no public access. No apps, no public email edge and no automatic log export. Optional `monitoring` supplies a reviewed Log Analytics quota; workspace/Insights reject public ingestion/query and local authentication, with 30-day workspace retention. They are intentionally disconnected: private Monitor Link Scope/DNS and authenticated redacted export remain prerequisites. The quota is not a hard spend cap. No live telemetry, workload or deployment; see ADR 0175.

## Composition and state gates (#205)

The single root composes optional services without remote-state reads. A combined mocked plan exercises all foundations together and rejects inconsistent PostgreSQL/vault Entra tenant inputs. The resource group also has a Terraform destruction guard. The synthetic `example.tfvars.example` leaves every optional service disabled. See [protected state and deployment gates](azure-terraform-state.md) before any real plan/apply. No state backend or live cloud resources are configured.

## Backend managed PostgreSQL authentication (#206/#207)

Host pools now support explicit opt-in Entra token refresh. See [restricted database runtime](database-runtime.md#explicit-azure-managed-identity-mode-207). Per-capability Terraform identities, SQL principal provisioning, actual private connectivity and rotation acceptance remain outstanding; do not deploy using a shared generic runtime identity.

## Internal artifact storage composition (#208)

Existing immutable Azure Blob and Linux local artifact adapters are now available through lazy `IArtifactStore` composition. Set `ArtifactStorage__Mode=AzureManagedIdentity`, `ArtifactStorage__Azure__Account`, `ArtifactStorage__Azure__Container`, `ArtifactStorage__Azure__ManagedIdentityClientId` only for a reviewed private preprovisioned container. No SAS, shared key, ambient credentials or custom endpoint. Local mode uses `ArtifactStorage__Local__Directory` on Linux. No HTTP exposure, automatic writes, container creation, data migration or S3 host composition. Encrypted bytes and authorized references remain caller responsibilities. Private DNS, scoped blob role, real provider acceptance and retention remain pending.

## Persistent Data Protection (#209)

Linux serving hosts can explicitly select `DataProtection__Mode=FileCertificate`, `DataProtection__ApplicationName`, `DataProtection__Directory`, `DataProtection__CertificatePath` and secret `DataProtection__CertificatePassword`. Use an existing dedicated 0700 ring mount and separate 0600 password-protected RSA PFX; stable discriminator only among intended replicas. Protect ancestors and all writers. New keys are certificate-encrypted; use a new empty ring or independently reviewed migrated encrypted keys (existing keys are not rewritten). Preserve ring and wrapping certificate together in protected recovery storage. Invalid configuration fails at registration; actual restart, replica and historical key decrypt acceptance remain mandatory. No automatic certificate rotation, Azure shared-volume provisioning or Blob/Key Vault key ring yet. Default mode and offline operations remain unchanged.

## Per-capability database identities (#210)

Select `database_capabilities` explicitly in the Terraform root. The nonempty selection must include `Postgres` and `PostgresTenant`; add only the exact enabled host capability names. The optional private PostgreSQL foundation is required. Each gets a dedicated user-assigned identity with destruction guard, distinct from generic runtime/pull identities. Outputs `database_managed_identity_client_ids` map to the backend configuration, and `database_capability_identities` include resource/principal IDs for later attachment and SQL principal provisioning. No owner/bootstrap identity, SQL grants or workload attachment. Provision Entra SQL principals with exact existing grants and verify actual role guards; attached identities are all accessible to the hosting process and do not provide process isolation. No apply or validation. See ADR 0181.

## Version-pinned Key Vault runtime secrets (#211)

Set `KeyVaultSecrets__Mode=VersionPinned`, `KeyVaultSecrets__VaultName`, `KeyVaultSecrets__ManagedIdentityClientId` and explicit `KeyVaultSecrets__References__<slot>__Name` / `__Version` (32 lowercase hex). Allowed slots are `DkimWrappingKey`, `SmtpPassword`, `DataProtectionCertificatePassword`. Remove direct configuration for referenced slots; other slots retain their ordinary configuration. Secrets must be enabled and have a future expiry. Serving startup reads only explicit versions into memory, all-or-nothing; no list, latest fallback, automatic refresh or offline initialization/restore/health-only reads. A 45-second startup deadline applies. Grant only necessary per-secret read access to a dedicated identity and protect configuration/memory from logging and dumps. Rotation needs coordinated restart and existing DKIM/key-ring migration policy; replacing a wrapping key is not a safe automatic rotation. No live vault access or RBAC created by this increment. See ADR 0182.

## Scoped runtime secret reader (#212)

Set `runtime_secret_names` only for existing approved secret names mapped to `DkimWrappingKey`, `SmtpPassword` or `DataProtectionCertificatePassword`. Terraform creates a dedicated reader and Key Vault Secrets User grants at each secret resource scope. No secret values or versions in state inputs. Use `runtime_secret_reader_client_id` for #211; the application pins versions, but Azure grants apply to the entire secret name, not only that version. Provision secrets first, verify RBAC and private access, and attach the reader only to the intended serving workload. No cloud apply or validation.

## Artifact container and scoped identity (#213)

Set `artifact_container_name` with private Blob enabled. A private ARM-managed container and dedicated identity receive only blob read/write data actions via a custom role at container scope. Output `artifact_storage_configuration` maps to the existing backend adapter settings. Azure read includes listing, and write may overwrite; conditional creation is enforced by the adapter, not by RBAC. No delete, management, storage key or delegation permission. Review role propagation and data-plane acceptance; do not treat this as immutable backup or WORM. No objects or live resources created.

## Entra SQL principal preparation (#214)

From a separately approved deployment, export only the named `database_capability_identities` Terraform output as JSON (never raw state). Run `python3 tools/azure/prepare_sql_principals.py /private/identities.json /private/new-principals.sql`. The output is review-only SQL for the postgres database, creates nonadmin service mappings by principal/object ID and refuses existing role names. Review fixed aliases against the current database-runtime grants and actual Entra objects. Execute manually as the approved Entra administrator only after verification; grant exact existing runtime functions/columns independently, then verify every role using existing startup guards. No automatic SQL connection, grants, password, or deployment. See ADR 0185 and [Microsoft documentation](https://learn.microsoft.com/en-us/azure/postgresql/security/security-manage-entra-users).

## Health-only Container App (#215)

Set `health_application_digest` to an independently reviewed sha256 digest of `rystem/application` in the dedicated private ACR. Requires the internal Container Apps environment and pull identity. One Consumption replica, no ingress, no runtime credentials, no database or mail/telemetry worker activation. Platform probes use `/api/health` on port 8080; this is liveness only and does not establish database readiness. The pull identity is the only assigned identity. No full application deployment, private portal or public edge yet. Verify digest provenance, private runner/image publication, role propagation and actual platform startup independently. See ADR 0186.

## Runtime composition and rollout (#216)

Combined mock plan covers all optional capability identities, scoped secret and artifact access and the health-only app together. Even when data services are selected, the health app attaches only the pull identity and has no ingress or data configuration. The synthetic example stays disabled by default. Follow [staged Azure runtime rollout gates](azure-runtime-rollout.md); no serving app, shared key-ring deployment, public email ingress, cloud apply or real acceptance yet.

## Shared Azure Data Protection (#217)

Select `DataProtection__Mode=AzureBlobKeyVault` with `DataProtection__ApplicationName` and `DataProtection__Azure__Account`, `__Container`, `__VaultName`, `__KeyName`, `__KeyVersion` (32 lowercase hex), `__ManagedIdentityClientId`. A dedicated existing private container stores `keys.xml`; the specified RSA Key Vault key wraps new Data Protection keys. No SAS, storage key, local certificate configuration or artifact-container reuse. Use the same application discriminator and ring only among intended replicas. Preserve previous key versions and encrypted ring backups, and validate real concurrent writes, restart/decryption and rollback. Key rotation requires a reviewed change of the pinned version; do not delete old wrapping keys. Official Azure SDK providers are used. No live cloud access or test execution. See ADR 0188 and https://learn.microsoft.com/en-us/aspnet/core/security/data-protection/configuration/overview.

## Shared Data Protection infrastructure (#218)

Set `shared_data_protection` only with private Blob and vault enabled. Supply dedicated container name, application discriminator, existing RSA wrapping key name and exact version. Terraform creates the private ring container, separate identity and container-scoped read/write role (no delete); Key Vault Crypto Service Encryption User is assigned at key-name scope. Pre-provision and verify the wrapping key separately with an approved key operator; the existing secret operator role does not create keys. Output `shared_data_protection_configuration` maps to #217. Retain historical versions; never share artifact and ring containers. RBAC does not enforce version pinning or prevent ring mutation by the authorized writer. Validate real RBAC, network and restart/recovery before serving. See ADR 0189.

## S3-compatible alternative (#219)

Opt-in `ArtifactStorage__Mode=S3Compatible` with `ArtifactStorage__S3__Endpoint` (HTTPS origin only), `__Region`, `__Bucket`, and separately protected `__AccessKey` / `__SecretKey`. The existing immutable adapter uses a dedicated owned SDK client, path-style addressing and no automatic SDK retries. No bucket creation or ambient credentials. Review DNS, TLS trust, proxy and SDK behavior, provider conditional writes and least-privilege bucket policy before production; credentials must never be logged. No public routes or migration. See ADR 0190.

## Database-ready private acceptance workload (#220)

Optional `database_application` supplies reviewed `image_digest`, a canonical trusted 10/8 IPv4 `dns_resolver` and `require_dns_ad=true`. The resolver is operator-provisioned and must validate DNSSEC; the Terraform root does not create it. Requires private registry/environment, PostgreSQL, explicit auth/tenant identities and shared Data Protection. One replica, no ingress, attaches only the pull, auth, tenant and ring identities even when other services are enabled. Fixed password-free connection strings with VerifyFull and mapped SQL aliases; review and provision principals, schema and exact grants independently before enabling. No migration, mail dispatch, public API, secret snapshot or telemetry. Platform probes use /api/health and /api/ready; readiness verifies schema version, not complete dependency or key-ring health. No HTTPS serving path yet. See ADR 0191.

## Combined data runtime composition (#221)

The synthetic full plan includes the shared key-ring infrastructure and both isolated acceptance workloads. It checks 18 distinct identity names, separate ring/artifact containers and explicit disabled email/secret/telemetry settings. Both workloads remain opt-in with no ingress. The example disables both. Updated [rollout gates](azure-runtime-rollout.md) distinguish database schema readiness from key-ring, DNSSEC, token renewal and authenticated serving acceptance. No test execution or deployment.

## Persistent key-ring startup gate (#222)

`DataProtection__VerifyOnStartup=true` opts into a synthetic protect/unprotect roundtrip using the configured persistent provider. The isolated database acceptance workload sets it explicitly. It fails startup for a rejected mode or unsuccessful roundtrip, may initialize a key in the ring and performs no user-data operation. This is not a read-only probe or proof of cross-replica/history recovery; verify those independently, along with actual SDK diagnostics, startup timing and scope enforcement. Default off, skipped by offline initialization and restore verification.

## Explicit backend TLS (#225)

Optional `BackendTls__Mode=ExplicitPfx` uses `BackendTls__Host`, `BackendTls__PfxBase64` (maximum 16 KiB decoded) and protected `BackendTls__Password`. Exact DNS SAN, RSA private key, non-CA certificate, server-auth EKU and more than seven days validity required. Kestrel listens with TLS 1.2/1.3 on 8443; no forwarded identity or scheme trust. Use a private directly trusted issuing CA; intermediate chain delivery is not implemented. Remove alternate configured Kestrel endpoints, certificates and URLs. Supply credentials through approved secret injection, never Terraform values or logs. Actual chain/hostname verification by the upstream proxy remains mandatory. Default modes unchanged; no live listener or test execution. See ADR 0196.

## Optional internal TCP TLS acceptance (#226)

Set `database_application.tls` with distinct `pfx_secret_name`, `pfx_secret_version`, `password_secret_name`, `password_secret_version` only after independently provisioning the matching password-protected RSA PFX (base64) and password in the private vault. Certificate DNS SAN must match `application.internal`; use a directly trusted private issuing CA and reviewed version pins. Terraform assigns a dedicated certificate reader and references only these secret versions, with no supplied secret values; protect state and verify provider behavior. The workload optionally enables environment-internal TCP on 8443 with direct Kestrel TLS and HTTPS probes. Other apps in that environment may reach it; no per-app network authorization, external ingress, public API or mail workers. Keep environment isolated. The default remains no ingress. Actual client trust, certificate delivery/rotation, private DNS and platform probe behavior need validation. See ADR 0197 and https://learn.microsoft.com/en-us/azure/container-apps/ingress-overview.

## Edge configuration handoff (#227)

The offline edge renderer prepares distinct NGINX config generations for private administration and public email, with explicitly reviewed DNS names, upstream targets/ports and TLS certificate name. It does not create Azure edge resources, certificates, DNS or ingress; private TCP connectivity and public email routing still require independent deployment design and acceptance. See [container deployment](container-deployment.md) and ADR 0198.

## Environment-only portal acceptance (#230)

Optional `admin_portal` requires database TLS acceptance. Supply `image_digest` of `rystem/admin-portal` built with #229 for the actual backend app name, canonical `host` and `tls_secrets` map with exactly `edge-crt`, `edge-key`, `upstream-ca`, each containing existing Key Vault `name` and 32-hex `version`. The values must be PEM text matching the reviewed host and private backend trust. Separate identity with name-scoped reads, Secret volume mapped to the three existing NGINX TLS paths, no credentials in the image or env. Internal TCP port 9443 (container 8443) is reachable only from the same environment; private browser/VNet connectivity is a separate gate. TCP probes do not validate TLS. Verify ACA mount schema, permissions, actual image config, certificate chain and NGINX route acceptance, with no public access. No build/apply/deployment. See ADR 0201.

## Email capability review contract (#231)

Select optional `email_candidate_profiles` from `api`, `dispatch`, `dns-refresh`, `retention` to generate the review-only `email_candidate_database_contract` output. It requires the exact distinct identities for selected profiles plus auth/tenant and uses fixed SQL role aliases and TLS VerifyFull. All activation flags remain false; no app consumes this output automatically. Dispatch identifies DKIM and SMTP secret slots without loading them. Provision principals and exact grants independently; review authenticated SMTP relay, DKIM key, DNS, public admission and worker activation before serving. DSN intake remains separate due to its protected collector/socket topology. No live plan/apply or tests. See ADR 0202.

## Combined private portal and email review (#232)

The extended runtime mock plan includes 20 distinct identity names, two environment-internal TLS apps on separate ports, the health-only app without ingress and the review-only email profile contract. The example keeps both portal and email profiles disabled. Review [the private TLS portal and email rollout gates](azure-runtime-rollout.md) before any deployment. No real cloud resources or public access configured. See ADR 0203.

## Explicit runtime profiles (#233)

`HostRuntime__Profile` defaults to `Combined` (existing behavior). Production-only alternatives: `Administration` (admin routes, optional DKIM administration, no worker/API), `EmailApi` (only public email routes, requires ExplicitPfx TLS), `Dispatch` (dispatch and DKIM enabled), `DnsRefresh` (domain and optional public DKIM publication refresh), `Retention` (retention only), `Webhooks` (sending [webhooks](webhooks.md) only). Each requires the corresponding explicit feature flags and rejects conflicting worker/API/DSN flags, offline initialization and development defaults. Nonadmin profiles do not use the administrative persistent key ring or admin cookies. All isolated profiles still require initialized administration security and auth/tenant database guards, so they do not yet isolate those SQL privileges. Use a disposable test DB and approved relay for eventual worker acceptance. See ADR 0204.

## Standalone private email API (#234)

Optional `email_api_application` requires reviewed image digest, trusted private IPv4 DNSSEC resolver and distinct existing PFX/password secret names and pinned versions. Certificate SAN `email-api.internal`, internal TCP 10443 to 8443. Requires private registry/environment/vault/database and seven database identities (auth, tenant, five API capabilities), plus pull and separate certificate reader. Uses `EmailApi` profile, no admin routes, shared key ring, dispatch or other worker, and no trusted forwarded address. Direct TLS and admission still require actual acceptance. Authenticated requests can enqueue, so use a disposable nonproduction database and no real dispatch worker. No public edge, apply or manual validation. See ADR 0205.

## Separate worker workloads (#235)

`email_worker_applications` maps `dispatch`, `dns-refresh`, `retention` to `image_digest`, `dns_resolver`, `activate=true`. Empty map creates nothing. One replica per selected worker, no ingress, exact worker capabilities plus existing auth/tenant guards and pull. Dispatch additionally requires `dispatch_relay` with reviewed host, port 587/StartTls or 465/ImplicitTls, username, controlled `dsn_return_path`, `wrapping_key_id`, `dkim_secret_version`, `smtp_secret_version`; `runtime_secret_names` must contain exactly DKIM and SMTP slots. Only dispatch attaches that reader and loads pinned enabled/unexpired secrets at startup. No values in Terraform inputs. Actual startup activates the selected worker and may send mail or purge data: use a disposable acceptance database and controlled SMTP sink first, not an existing production outbox. DNS refresh profile checks domains and public DKIM publication, independently of private key generation. No DSN or public ingress. No apply, tests or relay access. See ADR 0206.

## Independent DKIM publication refresh (#237)

`EmailDns__RefreshDkim=true` enables public-key DNS publication refresh in the standalone DNS worker. Azure DNS workload sets this explicitly and keeps `EmailDkim__Enabled=false` and secret snapshot disabled. The existing DNS worker role already has the four restricted domain/DKIM claim and complete functions. No private-key access or new SQL grants. Combined deployments with the setting omitted retain their prior EmailDkim:Enabled behavior. See ADR 0207; no test execution or deployment.

## Split workload composition (#236)

The database acceptance app now explicitly selects the Administration profile. The expanded mock scenario includes 21 distinct identity resource names and seven workloads, three distinct internal TCP ports, separate API and worker profiles, exact dispatch secret slots and independently enabled DKIM publication refresh. Example keeps API and workers disabled. The email candidate contract remains review-only even when separate workloads are explicitly selected. Follow [split workload rollout and rollback gates](azure-runtime-rollout.md); no public ingress or DSN collector, cloud deployment, manual validation or production readiness. See ADR 0208.

## Private email edge acceptance (#239)

Optional `email_edge` uses the independently reviewed `rystem/email-edge` image from #238 with `image_digest`, `host` and exactly three `tls_secrets` (`edge-crt`, `edge-key`, `upstream-ca`, each name/version). Requires the isolated email API; use its actual app DNS name, port 10443 and TLS SAN `email-api.internal` when preparing the image. The edge has only pull and separate TLS identities, no database or worker credentials. Internal TCP 11443 remains environment-only; a public network boundary and independent acceptance are still required. Backend peer buckets may aggregate proxy traffic. Verify platform mount schema/permissions, real CA trust, rate admission and denial of admin routes before exposure. No cloud apply or tests. See ADR 0210.

## Per-profile aggregate telemetry (#240)

Optional `aggregate_telemetry = { collector_host = "metrics.internal", profiles = ["api", "retention"] }` selects explicitly configured workloads for HTTPS OTLP metrics on port 4318. Isolated API exports only its API meter; workers export only worker metrics, with a fixed runtime-profile resource label. All other workloads stay disabled. The endpoint must already exist and be independently reviewed for private DNS/routing, CA trust, access controls, retention and downstream ingestion; `.internal` alone does not establish privacy. No collector, Azure Monitor linkage, log/trace export or arbitrary OTEL settings are configured here. See ADR 0212. Tests deferred to explicit validation tags.

## Native Azure edge secret volume layout (#243)

This supersedes earlier selective filename mapping instructions: the AzureRM Secret volume mounts the three app-level TLS secrets by name as `/tls/edge-crt`, `/tls/edge-key`, `/tls/upstream-ca`. For the Azure portal image use `prepare_portal_image.py --azure-secret-volume` with the explicit host/upstream/peer arguments; the email edge image uses this layout automatically. Rebuild and review both image digests before deploying this configuration; do not reuse old image contexts. Local Compose still uses dotted PEM filenames and the default portal image. Verify actual mounted filenames and UID access before serving. Corrected the email edge output upstream to the isolated email API. No deployment or test tag. See ADR 0214.

## Azure Monitor Private Link (#244)

Optional `enable_monitor_private_link=true` requires `monitoring`. Creates a PrivateOnly ingestion/query AMPLS, scopes the dedicated Log Analytics workspace and Application Insights component, and configures one private endpoint with the five Azure Monitor DNS zones. Reuses the existing Blob DNS zone/link, even when no storage account is selected. Review the impact on every network using these DNS zones: Monitor global endpoint mappings can affect other workspaces and resources outside the intended scope. Verify DNS forwarders, private endpoint approval, actual ingestion/query API support and independent authentication; not every metrics API supports private link. No collector, role assignment or application export is activated. Reference: https://learn.microsoft.com/en-us/azure/azure-monitor/fundamentals/private-link-configure . No real plan/apply or tests. See ADR 0215.

## Explicit VNet client access to selected edges (#245)

Optional `private_edge_access = ["admin", "email"]` requires the respective existing edges. The internal ACA environment remains private with public network access disabled; its app ingress flag `external_enabled=true` permits outside-environment access via the internal load balancer, not public internet. Only selected edge apps change; backend APIs and workers remain environment-only or without ingress. Exact host private DNS zones map each selected origin to the environment's private IP. Review zone collisions, forwarding, VPN/peering, subnet ACLs and authorization independently; this is not a per-client network policy. `private_edge_client_urls` reports configuration URLs on 9443/11443, not verified reachability. No public DNS, load balancer or internet ingress provisioned. See ADR 0216 and https://learn.microsoft.com/en-us/azure/container-apps/ingress-how-to. No test tag or apply.

## Historical provider validation correction (#246)

The archived Terraform validation run 49311367825 using AzureRM 4.81.0 rejected `logs_destination="none"`. Configuration and mock assertions now use an empty destination (no automatic log export). Insights explicitly disables local authentication via the positive flag, and container-scoped grants use the ARM ID of the ARM-created container. These changes do not activate telemetry or broaden permissions. Verify in the next tagged validation; no tests or cloud operations initiated. See ADR 0217.

## Managed private metrics collector (#252)

Optional `metrics_collector` selects a reviewed `rystem/metrics-collector` digest and two versioned TLS references named `server-crt` and `server-key`. Build its context with `prepare_metrics_collector.py --azure-secret-volume`. The internal TCP app on 4318 has only registry pull and two-secret certificate-reader identities; no external ingress, scrape port, database or dispatch access. Its short app DNS name is the prefix truncated to 23 characters plus `-metrics`; issue a private server certificate with that exact DNS SAN and verify runtime DNS/TLS and native Secret volume permissions. Configure `aggregate_telemetry` independently with that exact short name, explicit selected existing profiles and `collector_ca_base64` containing the reviewed public DER CA (never a private key). Terraform checks shape only; the application checks the actual CA. With no managed collector, the existing reviewed `.internal` endpoint is still supported. TCP probes only check socket availability. Trusted environment publishers only: no mTLS, no external exporter or Azure Monitor authentication. No apply, image build or tag. See ADR 0223.

## Workload naming and release inventory (#254)

All nine selectable Container Apps now use a shared deterministic app-name contract and the five TCP ingress ports are centralized. Reject consecutive hyphens in prefixes, trim a trailing hyphen after truncation, and reject all-zero image digests. Existing valid app names are preserved. The `runtime_workload_inventory` output reports requested profile, app name, fixed repository, digest, TCP port and configured visibility for review only. Use it when reviewing the rendered upstream and collector TLS SAN, image provenance and release metadata; it is not proof of actual applied state or connectivity. The combined mock fixture includes nine workloads, 23 distinct identity resource names, private ingress and only API/dispatch metrics enabled explicitly. No test tag or deployment. See ADR 0225.

## Runtime secret reference inventory (#261)

The `runtime_secret_reference_inventory` output derives metadata from the actual configured reference maps: workload, slot, secret name, version and intended reader identity name. Separately report name-scoped runtime grants that are not bound to a selected dispatch workload, with no claimed version. Existing component gates enforce case-insensitive name separation, and version validators reject all-zero placeholders. The combined nine-workload mTLS scenario has 19 pinned references and no unbound grants. This output is for protected operator review and release reconciliation, not proof of deployed permissions or secret availability; names and versions are operationally sensitive metadata. Never include secret payloads. No Key Vault access, plan, apply or validation tag. See ADR 0232.

## Email templates (011 Phase 9)

This root has one switch, `email_templates` (default `false`, kept `false` in `example.tfvars.example`). It sets `EmailTemplates__Enabled=true` on the `database_application` and `email_api_application` workloads; no other workload needs it. The root does not apply database grants. Order: upgrade the database and apply `roles/rystem_tenant.sql` ([database runtime](database-runtime.md#schema-57-to-59-email-templates-adr-0266)); to switch on, apply `deploy/database/optional/email_templates.sql`, then set the variable and apply; the API does not start when flag and grants disagree. To switch off, revoke the three functions and set `false` in the same maintenance window. The admin edge configuration must be the current one. Verified with mocked Terraform tests only; no cloud apply. The one-command installation has its own setting ([Azure installation](azure-install.md#email-templates)).

