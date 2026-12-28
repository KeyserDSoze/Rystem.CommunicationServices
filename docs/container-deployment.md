# Container packaging and deployment preparation

The root-context multi-stage build provides two images; neither enables the public API, SMTP dispatch, DSN intake or collector automatically. They use the official .NET 11 ASP.NET runtime and its non-root application UID. For release builds, review and pin the SDK/runtime image digests via the Docker build arguments; the checked-in defaults are floating major/minor tags.

```sh
docker build -f deploy/Dockerfile --target application -t rystem-application:local .
docker build -f deploy/Dockerfile --target collector -t rystem-collector:local .
```

Local health-only smoke (no database or mail):
```sh
docker run --rm -p 127.0.0.1:8080:8080 \
  --read-only --cap-drop ALL --security-opt no-new-privileges \
  --tmpfs /tmp:rw,noexec,nosuid,nodev,size=32m \
  -e Administration__Enabled=false rystem-application:local
```
`/api/health` is liveness only, not dependency readiness. CI runs `bash tools/containers/run-smoke.sh` with isolated disposable images and private directories.

## Runtime boundaries

- Provision PostgreSQL and DNS separately. Run schema initialization offline with the migration credential; never expose owner credentials to runtime. Follow database-runtime.md and public-email-api.md for the dedicated roles. Public API remains explicitly opt-in. Configure real HTTPS on Kestrel or a separately reviewed trusted proxy/TLS path; do not blindly trust Forwarded headers. The image's default HTTP port is for liveness/explicit deployment configuration, not a public HTTPS listener.
- Provision TLS certificate, ASP.NET Data Protection keys (persistent private storage shared only by the intended host replicas), DKIM wrapping secret, restricted connections and any DSN attestation secret outside the image. Do not bake them into build args or layers. The current host expects its existing configuration keys; a deployment secret provider must supply them. Do not publish PostgreSQL, private socket, relay or admin-only interfaces indiscriminately.
- Use read-only root filesystem, dropped capabilities, no-new-privileges and separate private writable mounts for data protection, spool, generation ledger, archive, capture and socket. Provision exact owner/modes and trusted ancestors. The collector and local intake must run with the same dedicated UID on the shared socket directory (0700, socket 0600). The collector's key is a separate 0600 file in a 0700 directory; it is not the DKIM wrapping key.
- Collector default entrypoint is the existing delivery pump. Supply the six existing positional arguments only after provisioning the socket/key/spool. For offline administration override the entrypoint with `/app/ledger-admin/PostfixLedgerAdmin`; collector inspection/staging/retirement commands use the default entrypoint. Stop delivery before offline operations. Network-none is suitable for offline admin and the Unix socket-only collector when shared mounts are established.
- The production relay must be separately authenticated, TLS-protected, outbound-only and correctly configured for controlled DSN return path, no open relay, protected capture and recipient provenance. The existing Postfix Dockerfile under tools/smtp is a disposable lab, **not** a production relay.

No secrets, deployment-specific compose topology, production relay, automatic capture, live public listener, Azure infrastructure or operational readiness is provisioned by this change. Validate real HTTPS, role guards, data protection, network restrictions, relay and DNS, retention and restore before exposing a deployment.

## Limited readiness (#150)

`GET /api/ready` returns only `{"ready":true}` (200) if administration is enabled and a bounded read of the runtime database schema version succeeds. Health-only mode, unavailable database or unsupported schema returns 503 with `{"ready":false}`; no-store, no diagnostics or credentials. `/api/health` remains liveness. This probe does not check every capability role, DNS, SMTP, worker backlog or DSN socket and must not be interpreted as a full delivery readiness guarantee. Startup privilege guards remain mandatory.

## Private reference Compose topology (#151)

`deploy/compose.yml` starts the serving application with direct Kestrel HTTPS on container port 8443, published only to host loopback. PostgreSQL, DNS, production relay and credentials are external operator-managed dependencies, not automatically provisioned. The collector is an explicit `collector` profile, uses the supervised private inbox and network-none; its attestation key directory is read-only. No automatic restart after failure (supervisor/operator review). Both use read-only roots and dropped capabilities. No automatic migration or test-domain defaults.

The application service runs the `Combined` profile. When its runtime env file sets `EmailPublicApi__Enabled=true`, retention and DNS refresh run by default and the file must also hold `ConnectionStrings__PostgresOutboxRetention`, `ConnectionStrings__PostgresDnsWorker` and `EmailDns__ResolverAddress`, or an explicit `EmailOutbox__RetentionEnabled=false` / `EmailDns__RefreshEnabled=false`. **Upgrading an existing installation erases message content older than 30 days and rows older than 90 days at the first retention run**; take a backup first ([database runtime](database-runtime.md#schema-41-outbox-capacity-and-worker-defaults-adr-0254)).

Create two private files outside the repository: a paths/env file containing the required RYSTEM_* variables below, and a runtime env file containing the actual restricted connection strings, resolver and feature configuration, TLS certificate password, and optional wrapping/attestation secrets. Restrict both to mode 0600. Never run `docker compose config` with real secrets in shared logs: it expands environment values. Docker administrators can inspect container configuration, so restrict daemon access; this reference is not a secret manager.

```text
RYSTEM_APPLICATION_IMAGE=<reviewed application image>
RYSTEM_COLLECTOR_IMAGE=<reviewed collector image>
RYSTEM_RUNTIME_ENV=<absolute private runtime env file>
RYSTEM_TLS_DIR=<absolute private directory with server.pfx>
RYSTEM_APP_STATE_DIR=<absolute private writable application state directory>
RYSTEM_SOCKET_DIR=<absolute private shared Unix socket directory>
RYSTEM_SPOOL_DIR=<absolute private spool>
RYSTEM_LEDGER_DIR=<absolute private ledger>
RYSTEM_INBOX_DIR=<absolute private producer inbox>
RYSTEM_KEYS_DIR=<absolute private directory with attestation.key>
RYSTEM_COLLECTOR_ID=<configured collector id>
RYSTEM_DSN_RETURN_PATH=<controlled canonical return address>
RYSTEM_HTTPS_PORT=8443
```

Provision all directories as separate nonnested directories under trusted ancestors, owned by the image non-root UID, mode 0700; private key file 0600 exactly 32 bytes. App state mount supplies HOME=/state for persistent ASP.NET Data Protection keys; protect the storage/backup and verify real restart behavior before release. Supply certificate password through ASPNETCORE_Kestrel__Certificates__Default__Password in runtime configuration, and ensure the certificate matches the client hostname. No plaintext HTTP proxy or forwarded-header trust is configured. Use external restricted PostgreSQL/DNS/SMTP endpoints reachable from the app network; no database or relay published by this manifest. Initialize schema separately with offline credentials before starting it.

```sh
docker compose --env-file /private/paths.env -f deploy/compose.yml up -d application
# After intake, producer custody and evidence registration have been independently verified:
docker compose --env-file /private/paths.env -f deploy/compose.yml --profile collector up -d collector
```

Do not start a second collector for the same spool. Stop it before offline spool administration; ledger registration must be coordinated with acquisition. No raw Postfix capture or publicly reachable listener is enabled. CI checks the rendered topology using only synthetic files; actual configured deployment, certificate validation, Data Protection persistence and network acceptance remain separate.

## Offline deployment preflight (#156)

Run `python3 tools/containers/preflight.py /private/paths.env --uid <reviewed-image-uid>` before Compose. This deliberately strict ASCII paths-file subset accepts only documented keys, unquoted literal values (no interpolation or whitespace), private absolute paths and separate nonnested directories owned by the intended non-root UID. The paths/runtime env files must be mode 0600 owned by the invoking operator; TLS and key files must be private and bounded. No secrets or paths in results, no shell sourcing, no container startup or mutation. This checks structural configuration only, not certificate validity, credential correctness, actual Compose environment precedence, ancestor ownership or live service readiness. Protect ancestors and independently validate the deployment. Runtime env contents are not parsed or printed.

## Optional NGINX email API edge (#159)

`deploy/nginx/nginx.conf` and `email-proxy.conf` are a reviewed reference, not an automatically started service. Replace the example public hostname and the private application certificate name consistently. Provision a separate edge TLS key/certificate and trusted upstream CA; run NGINX non-root with read-only config, read-only root and private writable `/tmp`. Route only the exact submission, canonical message-status, message events (`.../events`, GET only, with `after` and `limit`), public API description (`/api/email/openapi.json`, GET only), hosted unsubscribe (`/api/email/unsubscribe/{token}`, GET and POST) and attachment upload (`/api/email/uploads`, with `upload-proxy.conf`) paths, never admin/readiness. Unsubscribe links have their own, wider rate limits, because mail providers post for many recipients from few addresses. Deploy the updated `nginx.conf` (and rebuild any edge image made from it) to expose the description. The backend must speak HTTPS with a matching certificate, reachable solely by the trusted edge for forwarded public traffic. Set `EmailPublicApi__TrustedProxyAddress` to the actual dedicated edge peer IP, not a CIDR or arbitrary shared gateway. NGINX overwrites the forwarded peer, strips other forwarding and cookies, limits bodies/connections/rates/timeouts, disables upstream retries and access/error logs to avoid sensitive URLs. Provide separate redacted operational metrics. No automatic public listener or compose overlay; validate real DNS, certificate renewal, client IP behavior, UID/mount permissions and network isolation before deployment. The isolated smoke uses a synthetic HTTPS echo upstream, not the application itself. The edge also sends HSTS and `nosniff` ([security headers](security.md#edge-response-headers-specification-012)); copy the updated files and rebuild any edge image when upgrading.

## TLS deployment acceptance probe (#160)

From an authorized operator host run `python3 tools/containers/verify-deployment.py --backend https://private-backend.example:8443 --backend-ca /private/backend-ca.pem --edge https://mail.example.test --edge-ca /private/edge-ca.pem`. Omit the edge arguments for direct backend-only acceptance, and omit CA options to use system trust. The probe verifies certificate/hostname, liveness and limited database readiness, and optionally checks the edge blocks private routes and requires Bearer authentication. No redirects, ambient HTTP proxy, credentials, SMTP, message creation or payload logging. One unauthenticated GET consumes normal ingress quota; a 429 is an inconclusive/failed acceptance, not bypassed. Per-operation timeouts and bounded response reads; no full delivery readiness, role audit, or production configuration changes.

Use the [authenticated outbound relay security probe](postfix-acceptance.md#authenticated-outbound-relay-security-probe-162) before enabling real dispatch. It never submits message data.

Ingress hardening (#163, ADR 0135): the reference edge rejects raw URI/normalized path mismatches (including encoding, dot segments, doubled slashes and unused query strings), sets no-store on all responses, and adds aggregate 64 simultaneous request / 50 requests-per-second bounds with bounded burst in addition to the per-peer limits. The upstream read inactivity timeout is 25 seconds, above the application's cooperative 20-second operation deadline; it is not a total request deadline. Proxy retries remain disabled. These are local edge limits, not distributed quotas. Synthetic acceptance covers ambiguous paths, cache headers and a burst rejection.

Production dispatch (#166, ADR 0137) requires both `EmailSmtp__Username` and `EmailSmtp__Password` in addition to the explicit host, port and mandatory TLS mode. Only Development and Testing hosts may use the existing unauthenticated isolated relay fixtures. No configuration flag bypasses this production check. Dispatch remains opt-in; credential validity and server policy must be checked independently with the relay probe. The SMTP adapter never falls back to anonymous delivery after authentication failure.

See the [dedicated authenticated submission reference](postfix-acceptance.md#dedicated-authenticated-submission-reference-167) for a restricted Postfix policy and offline comparison. External SASL, maps, trust and actual relay validation remain mandatory.

Before deployment, prepare coordinated encrypted backup generations and independent recovery verification as described in [backup and recovery](backup-recovery.md).

## Email templates

[Email templates](email-templates.md) are off. `deploy/compose.yml` sets `EmailTemplates__Enabled` on the application from `RYSTEM_EMAIL_TEMPLATES` (default `false`), which overrides the runtime environment file. `deploy/compose.admin.yml` needs no setting: `admin-nginx.conf` already admits the template routes, which answer 404 while templates are off.

Upgrading from an earlier version, in this order:

1. Back up, stop the application and the workers, and run the initialization ([database runtime](database-runtime.md#schema-57-to-59-email-templates-adr-0266)).
2. Apply the grants: `provision.sh grant`, with `RYSTEM_EMAIL_TEMPLATES=true` to switch templates on (by hand: the role files, then `deploy/database/optional/email_templates.sql`).
3. Deploy the updated `admin-nginx.conf`.
4. Put `RYSTEM_EMAIL_TEMPLATES=true` in the private paths file (or leave it out) and start the application.

Keep the variable set on every later `grant`, or the grants are removed and the application with the public API does not start. To switch off or roll back the feature: remove the variable, run `grant` again and recreate the application. Do not drop tables or columns; returning to an older build needs the backup.

## Private administrative edge reference (#193)

`deploy/nginx/admin-nginx.conf` and `admin-proxy.conf` are a separate, opt-in HTTPS reference. Mount a reviewed static `src/frontend/dist` at `/portal`, config files read-only, edge TLS pair and upstream CA privately, run as non-root with read-only root and writable `/tmp`. Replace `admin.example.test` and `application.internal` consistently; backend must speak HTTPS with matching upstream certificate. Restrict ingress to an operator network or host loopback, and do not share origin with public email ingress. Only enumerated admin methods/paths and bounded pagination queries pass; cookies and CSRF pass, incoming forwarded headers and Bearer authorization are stripped. The edge limits are a flood guard sized for people using the portal: 20 requests a second (burst 60) and 16 connections per client address, 100 a second (burst 200) and 64 connections in total; its own `429` carries `Retry-After`. Sign-in, DNS and provider budgets are the application's. [One-click DNS apply](dns-providers.md) is off unless configured. The existing public edge continues to deny admin routes. The edge overwrites `X-Forwarded-For` with its peer; set `Administration__TrustedProxyAddress` on the application to the edge's one address (give it a fixed address on the private network) so clients are throttled separately. Without it they share one limit, though known browsers are unaffected ([sign-in limits](admin-api.md#sign-in-limits)). No production deployment yet; the isolated smoke uses a synthetic HTTPS echo service and static fixture. Browser against the real backend is covered by the [local stack](getting-started.md#try-it-on-your-machine) end-to-end test. Do not mount development credentials or source files as portal assets. The edge sends HSTS, a restrictive Content-Security-Policy and the cross-origin and permissions headers on every response ([security headers](security.md#edge-response-headers-specification-012)). Deploy both updated files together and rebuild any portal image made from them; the previous configuration is the rollback. The deployment probe now fails an admin origin without HSTS and the policy, and a public edge without HSTS and `nosniff`.

## Optional administrative Compose overlay (#194)

Use the existing base Compose file plus `deploy/compose.admin.yml`, with explicit `admin` profile. The admin service is non-root UID/GID 101, has a read-only root and four read-only mounts, no runtime secret environment, no public listener, and no automatic restart. Its only published port is IPv4 loopback, default 9443. The application still has its existing private loopback port. Provision and review a dedicated administrative TLS directory readable by UID 101 with `edge.crt`, `edge.key` and `upstream-ca.crt`; never share the application TLS/state directories. Protect the private key and directory ancestors. Mount the reviewed web export only, not the source tree.

Supply a separate mode-0600 admin paths file with these keys (placeholders, not actual values):

```text
RYSTEM_ADMIN_NGINX_IMAGE=<reviewed-digest-pinned-image>
RYSTEM_ADMIN_PORTAL_DIR=<absolute-reviewed-dist-directory>
RYSTEM_ADMIN_TLS_DIR=<absolute-private-admin-tls-directory>
RYSTEM_ADMIN_HTTPS_PORT=9443
```

```sh
docker compose --env-file /private/paths.env --env-file /private/admin.env \
  -f deploy/compose.yml -f deploy/compose.admin.yml --profile admin up -d admin-portal
```

Review and replace example hostnames consistently in the NGINX reference before use. Local DNS/hosts or a trusted tunnel must preserve the dedicated HTTPS hostname and port. Do not expose the loopback binding through an unrestricted tunnel, reverse proxy or shared host. Older Docker releases may have loopback publishing limitations; validate host firewall and actual reachability. Existing base preflight does not check this second paths file. Configuration-only CI uses synthetic paths; no live deployment acceptance or production readiness is claimed.

### Administrative overlay preflight (#195)

Run `python3 tools/containers/admin_preflight.py /private/paths.env /private/admin.env` after the base preflight. Requires digest-pinned NGINX image, distinct paths/ports, dedicated UID-101 TLS directory mode 0700 with exactly the three mode-0600 files, and operator-owned reviewed static export directories 0755/files 0644. The bounded asset allowlist rejects links, source maps, unexpected files and missing PWA/bundle assets. Use a trusted quiescent tree; no certificate, integrity, actual Compose or ancestor ownership proof. No secrets or paths in results. Unit fixtures pending execution.

### Private administrative TLS acceptance (#196)

Extend the existing deployment probe with `--admin https://admin.example.test:9443 --admin-ca /private/admin-ca.pem` from an authorized operator host. Checks distinct HTTPS origin, bounded static shell/PWA metadata, security/no-store headers, anonymous admin denial, blocked public/readiness paths and ambiguous URI rejection. No authentication, redirects, cookies or writes. A 429 or mismatch fails acceptance; never bypass quotas. Not full browser or deployment readiness. Synthetic TLS fixtures pending.

### Certificate material and renewal readiness (#197)

See [administrative TLS renewal runbook](admin-tls-renewal.md) for staged offline chain, key, hostname and expiry validation and manual renewal/rollback. This is not automatic ACME issuance or deployment.

### Portal candidate artifact integrity (#198)

Frontend CI prepares a candidate artifact after build and synthetic tests: static dist and external portal-release.json, bound to GITHUB_SHA. The known Expo metadata.json is build-only and excluded. All other unexpected files fail closed. On the operator host extract into a private staging tree, review provenance and normalize reviewed static directories to 0755/files to 0644. Verify with `python3 tools/containers/portal_release.py verify --portal /private/dist --manifest /private/portal-release.json --commit <reviewed-full-git-sha>`. Keep the manifest outside the served tree, obtain it independently from trusted CI, and use the exact verified tree for the read-only mount. A manifest is not a signature, secret scan or guarantee of reproducibility. Reviewed lockfile, dependency/image review and live acceptance remain mandatory. No deployment occurs in CI.

### Explicit persistent Data Protection (#209)

The Linux host supports optional certificate-encrypted filesystem key persistence; see [configuration](azure-deployment.md#persistent-data-protection-209). Provision separate trusted mounts and recovery of both ring and wrapping key. Existing Compose mounts/default mode remain unchanged; do not assume replicas or certificate rotation are validated.

### Private ingress route contract (#223)

The private NGINX map now admits the existing POST domain release endpoint and matches audit case-sensitively. A static contract checks literal admin endpoint mappings against ingress rules, and the synthetic smoke fixture covers forwarding and denial. Backend authorization/CSRF remain mandatory. This is not a frontend release button or production authorization test. No public email edge changes. See ADR 0194.

### Portal image packaging (#224)

After independently reviewing the static export, SHA-256 manifest, source checkout and pinned NGINX digest, run `python3 tools/containers/prepare_portal_image.py --portal /private/dist --manifest /private/portal-release.json --commit <reviewed-full-sha> --nginx-image <reviewed-nginx@sha256:digest> --output /private/new-context`. This stages only verified static files and the reference NGINX configs; manifest is excluded from Docker context. A subsequent explicitly approved Docker build from that context needs no package install or TLS secrets; provide certificates externally at runtime and retain the non-root/read-only constraints. Reference hostnames still require reviewed configuration. No image built, pushed, signed or deployed by preparation. See ADR 0195.

### Offline deployment-specific edge configuration (#227)

`python3 tools/containers/render_edges.py --output /private/new-edge-generation --admin-host admin.example.org --email-host mail.example.org --admin-upstream application --email-upstream application --admin-tls-name application.internal --email-tls-name application.internal` renders separate `admin/` and `email/` configs. Optional per-edge `--admin-upstream-port` and `--email-upstream-port` default to 8443. Only reviewed DNS origins, DNS upstream names and TLS peer names/ports are substituted; route admission, forwarded-header policy and verified upstream TLS stay unchanged. Keep both origins, certificates and network policies separate. Render does not deploy, provision DNS or issue certificates. Generated directories are operator-controlled; bind only the intended config files, keep TLS external, review and run nginx -t and acceptance before serving. Restart/reload explicitly if upstream DNS changes. For Azure internal TCP, use the actual private app service name as upstream target and certificate SAN as TLS name; the admin edge must have appropriate private connectivity. See ADR 0198.

### Alternative packaged portal overlay (#228)

Use `deploy/compose.admin-image.yml` instead of `deploy/compose.admin.yml` with the base topology. The independently reviewed portal image from #224 contains the static export. Its private paths file includes `RYSTEM_ADMIN_PORTAL_IMAGE` (digest), `RYSTEM_ADMIN_CONFIG_DIR` (rendered admin directory), `RYSTEM_ADMIN_TLS_DIR`, `RYSTEM_ADMIN_HOST`, `RYSTEM_ADMIN_UPSTREAM_TLS_NAME`, optional `RYSTEM_ADMIN_HTTPS_PORT`. Render the admin upstream as `application:8443` for this Compose topology. Run `python3 tools/containers/admin_image_preflight.py /private/paths.env /private/admin-image.env` after base preflight. It compares exact rendered configuration, checks private/disjoint TLS mounts, port and image digest syntax; it does not inspect the image or validate certificates. Configuration and TLS remain read-only external mounts, no static mount, loopback-only publication. Do not combine the two admin overlays. No container started. See ADR 0199.

### Deployment-bound image context (#229)

For an Azure portal image, add `--admin-host admin.example.org --upstream rystem-lab-dbcheck --tls-name application.internal --upstream-port 8443` to the verified preparation command. All three names must be supplied together. The same strict edge renderer is used, with route and TLS policies intact. Review `context-review.json` (static manifest/config hashes, portal revision, base digest) alongside the exact config source checkout and actual built image digest. The receipt is excluded from Docker context and is not signed provenance. No credentials, certificates, image build or push.

## Dedicated email edge image context (#238)

Run `python3 tools/containers/prepare_email_edge_image.py --output /private/new-email-edge --nginx-image <reviewed-nginx@sha256:digest> --host mail.example.org --upstream rystem-lab-emailapi --tls-name email-api.internal --upstream-port 10443` to prepare an independent email-only context. The strict route, method, size and upstream TLS policies remain. The ACA variant strips forwarded client IP; backend peer-based rate buckets may aggregate many callers, so validate capacity and do not claim client-IP attribution. The original fixed-peer on-prem configuration is unchanged. Review hashes in `context-review.json` independently of the final image digest; no TLS files, static portal, build, push or live ingress. See ADR 0209.

### Azure edge images (#243)

Azure portal packaging requires `--azure-secret-volume`, with explicit host/upstream/TLS name. The dedicated Azure email edge uses native Secret volume names automatically. Review the `tlsLayout` receipt field: `azure-secret-volume` uses hyphenated filenames, `pem-files` preserves local Compose dotted PEM filenames. Never reuse the wrong image for a deployment. No credentials enter image contexts.

## Split backend acceptance (#248)

For separated administration and email API workloads, extend `tools/containers/verify-deployment.py` with `--email-backend https://email-api.internal:10443 --email-backend-ca /private/email-ca.pem`, using the actual approved reachable hostname and TLS port. All provided HTTPS origins must be distinct; explicit CA trust is independently reviewed. The administrative backend must deny the email status route, and the isolated email backend must deny admin routes, pass health/readiness and require Bearer for a synthetic status ID. The optional email edge and private portal checks remain available. GET-only; anonymous status admission may update throttling counters. Do not schedule frequent probes or infer delivery/authorization acceptance. No live probe or test executed. See ADR 0219.

## Public email edge release review (#257)

Before considering public ingress, use the [offline email edge release review](email-edge-release.md). It verifies exact rendered context/receipt, strict single DNS SAN and independent trust anchor certificates, but does not bind the built digest to source or prove DNS ownership. No exposure or issuance is performed.

## Attachments (001)

[Attachments](public-email-api.md#attachments) are off unless the runtime environment file sets `EmailAttachments__Enabled=true`, `ContentStorage__*` with a content key, `ConnectionStrings__PostgresEmailUpload` and `ConnectionStrings__PostgresContentRetention` ([database runtime](database-runtime.md#schema-77-to-79-attachments-adr-0282)). With `Local` storage point `ContentStorage__Local__Path` at a folder of a backed-up volume, such as `/state/content`.

`deploy/compose.yml` spools messages with files under `/state/spool`, at most 1024 MiB of them (`EmailOutbox__SpoolSizeMiB`); keep that much free. The virus scanner that organizations require by default is added with an overlay:

```sh
docker compose --env-file /private/paths.env --env-file /private/scanner.env \
  -f deploy/compose.yml -f deploy/compose.scanner.yml up -d
```

`scanner.env` holds `RYSTEM_CLAMAV_IMAGE`, built from `infra/azure/images/clamav.Dockerfile`, whose limits attachments rely on. The [scanner](malware-scanning.md) needs about 2 GiB of memory, downloads its signatures from the ClamAV mirrors and publishes no port. The scanner service has been started on its own on an isolated network; the overlay with the application has not.

A delivery host that sends such messages (`deploy/compose.delivery.yml`) needs the same content storage and key, and the scanner named in its environment file (`ContentScanner__Clamd__Host`). It spools in a memory-backed folder of up to 1 GiB, of which only what is being sent is used; a smaller folder lets fewer large messages be sent at once, and one below 144 MiB stops the host.

## Delivery host

`deploy/compose.delivery.yml` runs the direct delivery host (image target `mailhost`) on a server of its own. It is not needed for relay delivery. Requirements, settings and checks are in [running direct delivery](direct-mx-operations.md).
