# Private App Service alternative

Issue #265, ADR 0236. The optional `app_service_health` object selects a globally unique name, reviewed `sha256:` digest and explicit P0v3/P1v3 Linux plan. It does not require the Container Apps environment. The fourth /24 is dedicated to App Service outbound integration. An independent pull-only identity accesses the private Premium ACR via VNet; inbound traffic uses the separate `sites` private endpoint and `privatelink.azurewebsites.net` zone. HTTPS is required; FTP and WebDeploy basic publishing authentication are disabled. The platform terminates TLS and routes to the health-only HTTP container on 8080. No administration, public email API, workers, database, SMTP, telemetry export or key ring. The paid plan is disabled by default. Review global name availability, regional SKU availability, actual provider behavior, registry DNS/identity, default hostname certificate, SCM access and platform diagnostics. VNet routing does not by itself prohibit internet egress; independently review routes/NSGs and platform dependencies. Private endpoint does not imply per-client authorization. No production App Service workload is supported by this increment, and no cloud resources are created by committing it.

References: https://learn.microsoft.com/en-us/azure/app-service/configure-custom-container and https://learn.microsoft.com/en-us/azure/app-service/networking/private-endpoint .

## Separate health acceptance and metadata review (#266)

Export the exact resolved app_service_health_acceptance output as a private operator-owned JSON file (0600), not full Terraform state. Compare it to the independently reviewed name, digest and SKU:

```sh
python3 tools/azure/review_app_service_candidate.py --inventory /private/appservice.json \
  --name rystem-lab-health-acceptance --digest sha256:<reviewed-digest> --sku P0v3
```

This only checks metadata agreement. After independent deployment approval, from the approved private client network, use the actual default hostname returned by App Service:

```sh
python3 tools/containers/verify-deployment.py --app-service-host rystem-lab-health-acceptance.azurewebsites.net
```

The dedicated mode uses standard system TLS trust and only bounded GETs: health must return Healthy, readiness must be 503 with ready=false and no-store, admin and email status routes must be absent. No credentials, submissions or redirects. It does not establish private DNS resolution, route provenance, public-network denial, SCM restrictions or image provenance. Check private endpoint approval, DNS addresses and negative access from an outside network separately. It is not a production readiness probe. No actual deployment or live probe run. See ADR 0237.

## Explicit minimal host (#267)

Both App Service and ACA health candidates now select `HostRuntime__Profile=HealthOnly`. This production-only branch requires administration and all email/telemetry flags disabled, no active Key Vault, direct TLS or persistent key-ring configuration, and no offline initialization. It registers only health checks and the fixed unavailable readiness response; it does not register application database, mail worker, artifact, admin/auth or aggregate telemetry services. Platform TLS remains external for App Service. Use an image built from a revision supporting this profile; older images will reject it. Existing combined mode and the explicit production service profiles retain their startup paths. This is not a guarantee about platform-injected diagnostics or OS/network policy. No runtime tests executed. See ADR 0238.

## Minimal managed database acceptance runtime (#268)

The new production-only `DatabaseCheck` profile requires administration and mail/telemetry features disabled and exactly two AzureManagedIdentity capability connections, with the fixed restricted role aliases, same Azure PostgreSQL host, database/schema rystem and VerifyFull TLS. It registers only those pools and health endpoints, runs the existing runtime role/schema guard with a bounded startup deadline and exposes the limited schema-version readiness check. It performs no migrations, bootstrap, worker operations, key-ring or secret loading. The underlying SQL roles are the existing operational auth/tenant roles, not new read-only principals: the acceptance code only performs guard/readiness queries, but a compromised process could use their granted privileges. Use an isolated reviewed environment and revoke/detach acceptance identities after use. Readiness is not a full tenant or service acceptance guarantee. Synthetic configuration tests prepared; no live database connection or validation run. See ADR 0239.

## Optional PostgreSQL acceptance in the same private App Service (#269)

Set `app_service_health.database_check = true` explicitly, alongside the private PostgreSQL foundation and both `Postgres` and `PostgresTenant` database capabilities. The existing App Service resource/plan and private endpoint are reused; default remains HealthOnly. The candidate attaches exactly the registry pull identity and the two existing database identities, with fixed role aliases and VerifyFull connection strings. Operator must provision the SQL principals independently and approve the isolated target; Terraform does not execute SQL or bootstrap. No other capability, administrative key ring or secret reader is attached. Existing operational auth/tenant roles are reused, not separate read-only SQL roles; use a dedicated acceptance environment and detach after the exercise. Output now includes `runtime_profile` to distinguish modes. No real plan/apply, build, database connection or tag. See ADR 0240.

## Explicit database acceptance checks (#270)

The candidate inventory must now contain `runtime_profile`. Re-export the output from the reviewed configuration rather than reusing a legacy metadata file without this field. The default expected profile is HealthOnly; for the optional DatabaseCheck candidate use:

```sh
python3 tools/azure/review_app_service_candidate.py --inventory /private/appservice.json \
  --name rystem-lab-health-acceptance --digest sha256:<reviewed-digest> --sku P0v3 --profile DatabaseCheck
python3 tools/containers/verify-deployment.py --app-service-host rystem-lab-health-acceptance.azurewebsites.net \
  --app-service-profile DatabaseCheck
```

DatabaseCheck requires a 200/no-store readiness response with ready=true, whereas HealthOnly requires 503/ready=false. Both require liveness and absent administration/email routes. This is a bounded GET-only probe, with no credential or message submission. The observed response cannot independently prove the running profile, startup role checks, SQL privileges, image identity, private routing or production readiness; inspect independent deployment evidence. No live request, tests or tag executed. See ADR 0241.

## Minimal key-ring acceptance runtime (#271)

The production-only `KeyRingCheck` profile is mutually distinct from `DatabaseCheck` and `HealthOnly`. Administration, mail, secrets, database, artifact and aggregate telemetry are disabled. `HostRuntime__AcceptanceRing` is an explicit 3–30-character lowercase suffix (no consecutive hyphens); the Azure ring requires application discriminator `acceptance-<suffix>-ring`, container `acceptance-<suffix>-keys` and key `acceptance-<suffix>-wrap`, with a nonzero pinned key version and explicit identity. These names are a guard, not proof of isolation; independently provision dedicated resources, never use a real administrative ring. On startup the existing synthetic Data Protection roundtrip may create an encrypted key in the dedicated Blob ring. `/api/ready` returns no-store `{ready:true,keyRingStartupVerified:true}` only after startup succeeded. It does not recheck Key Vault or storage per request, prove cross-restart persistence, or prove revocation/rotation behavior. No public/admin/email routes are mapped. No real ring access, build, test or tag. See ADR 0242.

## Optional private acceptance ring resources (#272)

Select `app_service_health.keyring_check = { suffix = "lab", key_version = "<reviewed-nonzero-32-hex-version>" }`, with `database_check = false` and the private Blob/Key Vault foundations. Independently create an RSA key named `acceptance-lab-wrap` in the approved vault. Terraform creates a disposable private container `acceptance-lab-keys`, a distinct identity and two scope-limited grants (container read/write and key crypto). No production ring, artifact container, database identity or secret reader is attached. The configuration rejects collisions with the configured shared production ring and artifact names; it does not inspect unrelated existing resources in the subscription. Use a separate acceptance environment and review actual RBAC, DNS, version and key custody. Removing the option can plan deletion of the disposable acceptance container and grants, so explicitly review that destructive change; never place production keys there. The shared storage and operational ring destruction guards remain unchanged. No key creation, plan/apply, build, test or tag. See ADR 0243.

## Explicit key-ring acceptance checks (#273)

For the dedicated KeyRingCheck candidate, compare the resolved inventory with the independently reviewed image and mode using `review_app_service_candidate.py --profile KeyRingCheck` and use the explicit platform HTTPS probe:

```sh
python3 tools/containers/verify-deployment.py --app-service-host rystem-lab-health-acceptance.azurewebsites.net \
  --app-service-profile KeyRingCheck
```

This mode requires liveness, a 200/no-store exact readiness object containing boolean ready=true and keyRingStartupVerified=true, and absent admin/email routes. DatabaseCheck still requires only ready=true; HealthOnly requires 503/ready=false. JSON numeric aliases are rejected. The result distinguishes database readiness from the reported startup cryptographic roundtrip and does not claim live Key Vault/Blob availability or private network verification. Review actual role assignments, independent resources, persisted ring content and restart/rotation evidence separately. No live request, test or tag. See ADR 0244.

## Explicit proxy transport acceptance (#274)

App Service terminates TLS before forwarding to the container (Microsoft: https://learn.microsoft.com/en-us/azure/app-service/containers/configure-language-dotnetcore). Do not globally enable forwarded headers or relax the existing admin HTTPS gate. `ProxyCheck` is a minimal, non-operational profile: require the actual reviewed default platform hostname, 1–8 distinct exact RFC1918 IPv4 immediate peer addresses in `HostRuntime__ProxyPeers` (comma-separated, no CIDR or whitespace), and `HostRuntime__ProxyHost`. Reject ambient forwarded-header enablement, operational features and database settings. A GET to `/api/ready` returns 200 with `ready=true,proxyTransportVerified=true` only when the immediate socket peer matches, incoming container scheme is HTTP, host matches and one exact `X-Forwarded-Proto: https` is present; otherwise 400/no-store. Never rewrite the request scheme, client IP or trust other forwarded headers. This is diagnostic only: a matching request does not prove that the platform sanitizes externally supplied headers or that its peers remain stable. Independently validate the platform path and negative cases before introducing any operational proxy mode. No live request or validation run. See ADR 0245.

## Optional private proxy acceptance mode (#275)

The existing acceptance App Service also accepts `proxy_check = { host = "<actual-default-hostname>", peers = ["<reviewed-immediate-private-peer>"] }`. It is mutually exclusive with database and ring modes; use the actual default hostname and exact independently reviewed socket peers, never assume the VNet integration subnet or private endpoint address is the proxy peer. The site postcondition requires the configured hostname to match the resolved platform default hostname. This mode remains private HTTPS at the platform, with the pull identity only and ambient forwarding disabled. Peer discovery and stability are deployment-specific; if no trustworthy bounded peer set is available, this mode must remain unavailable. No operational routes, plan/apply, live probes, tests or tag. See ADR 0246.

## Explicit proxy transport acceptance and operational gate (#276)

Review the resolved candidate and separate transport inventories as described in #278 below, using the independently reviewed name, digest, SKU, hostname and exact peer set. From the approved private network, after an independently authorized deployment, use:

```sh
python3 tools/containers/verify-deployment.py --app-service-host rystem-lab-health-acceptance.azurewebsites.net \
  --app-service-profile ProxyCheck
```

This GET-only probe requires 200 Healthy, exact no-store boolean readiness `{"ready":true,"proxyTransportVerified":true}` and denied admin/email routes. It does not submit credentials, mutate scheme/identity or infer actual network access. The reported proxy condition is independent from database and key-ring readiness. The offline inventory comparison checks configured metadata, not observed socket peers or network policy.

Before considering an operational App Service administration mode, record independently reviewed evidence for each of the following, against the same pinned candidate and actual platform hostname:

- Private endpoint approval, correct private DNS and denial from unapproved/external networks; no bypass via SCM, alternate hostnames, direct container access or other routes.
- Actual immediate peer identity, bounded trusted set and behavior after restart/scale/replacement. A private IP alone is not evidence that the peer is a trusted platform proxy. If the set is not stable or verifiable, do not widen it to a whole subnet or enable trust-all forwarding.
- Platform treatment of caller-supplied, duplicated and comma-separated scheme headers, wrong Host and HTTP requests. Require independent evidence that untrusted input cannot cause false HTTPS authorization. A successful response for an already encrypted request is not proof of header sanitization. Run negative cases only against the approved non-operational acceptance site, without credentials.
- Separate successful database and key-ring acceptance, restricted role mapping, encrypted ring persistence across restart, and approved operational ring configuration. Do not copy the disposable acceptance key ring into the admin service.
- A future reviewed application transport implementation that preserves secure cookies, CSRF, existing authentication/authorization, rate admission and fail-closed behavior. Do not set global ASPNETCORE_FORWARDEDHEADERS_ENABLED=true or infer a trusted client address from X-Forwarded-For.

Keep the existing ACA direct-TLS operational topology unchanged until all evidence is reviewed. No operational App Service admin mode is introduced by this increment. No live probes, tests or tag. See ADR 0247.

## Strict readiness JSON contract (#277)

Both the operational direct HTTPS backend probe and all App Service acceptance profiles require a UTF-8 JSON object with the exact expected keys and actual boolean values. Duplicate member names (including identical values), numeric substitutes, unexpected members, malformed or deeply nested documents are refused rather than normalized into successful readiness evidence. Status codes, no-store, bounded response size and the existing route checks are unchanged. This improves the response contract only; it does not attest network identity or deployment provenance. Synthetic regression cases are prepared, not executed. See ADR 0248.

## Bind the proxy inventory to independent transport review (#278)

The existing `app_service_health_acceptance` schema is unchanged. Only ProxyCheck exports the additional sensitive `app_service_proxy_acceptance` output. Re-export both resolved outputs from the same reviewed configuration to operator-owned absolute-path files (0600, no links). Do not dump state, include the output in logs, or commit the private files. Terraform sensitivity suppresses normal display but does not encrypt state or prevent explicit JSON export.

```sh
python3 tools/azure/review_app_service_candidate.py --inventory /private/appservice.json \
  --name rystem-lab-health-acceptance --digest sha256:<reviewed-digest> --sku P0v3 \
  --profile ProxyCheck --proxy-inventory /private/appservice-proxy.json \
  --proxy-host rystem-lab-health-acceptance.azurewebsites.net \
  --proxy-peer 10.1.2.3 --proxy-peer 172.16.0.4
```

The example peers are synthetic, not recommended Azure addresses. Supply the actual independently reviewed hostname and 1–8 exact private immediate IPv4 peers; do not copy them from the candidate output to manufacture agreement. The reviewer rejects missing or unexpected metadata, a changed host/image/peer set, duplicate/noncanonical peers and ambient forwarding. Other profiles reject all proxy arguments and retain the prior inventory contract. Peer addresses are not printed by the tool; use a private shell and protect command history. Metadata agreement does not authenticate the proxy or establish that the platform sanitizes forwarded headers. No live probes, Terraform execution, tests or tag. See ADR 0249.
