# Implementation Plan: TLS certificates and ACME lifecycle

**Branch**: `main` | **Feature Directory**: `specs/006-tls-acme` | **Date**: 2026-12-24 | **Spec**: [spec.md](./spec.md)

## Summary

Introduce the certificate source contract with a file adapter, then shared encrypted custody in PostgreSQL, an in-house ACME v2 client, a leased lifecycle worker, DNS-01 through feature 005, file export for the NGINX edge and admin visibility.

## Delivery order

1. **MVP, relay**: platform and managed certificates on the 007 Container Apps ingress, served-certificate expiry view. No new database table, private key handling in the application or package.
2. **MVP, direct delivery**: certificate source contract and file adapter for the bounce listener.
3. **Later**: shared custody → ACME HTTP-01 → renewal and rollback → DNS-01 → mail and tenant hosts, edge export.

### MVP design (Azure)

Feature 007 owns the ingress, allow list, vault and alerts. Public certificates are managed by Azure: the installer binds a free managed certificate to a custom API name (CNAME validation) and otherwise uses the platform host names; the allow-listed portal always uses the platform name. The installer's seed job creates an internal CA and backend certificate in Key Vault; the edge sidecar verifies it over loopback, so the application needs no forwarded-scheme trust. Owner decision 2026-12-24: no Application Gateway, no VPN.

`Certificates:Monitor:HostNames` lists operator-configured names. `TlsCertificateProbe` (Infrastructures) connects to port 443 with SNI, validates chain and name, and returns validity only; bounded timeout, cached five minutes. `GET /api/admin/platform/certificates` and aggregate metrics expose it. The probe runs in the portal, which reaches the public names; the portal's own name answers it only if the environment's outbound address is allowed, so it is monitored from outside or omitted.

For the bounce host, 007 delivers chain and key files from Key Vault to the mail VM and `FileCertificateSource` serves them to 004's `mx` role.

## Technical Context

**Language/Version**: .NET 11; SDK selected by `global.json`
**Primary Dependencies**: BCL `System.Security.Cryptography`, `System.Net.Security`, `HttpClient`; Npgsql; no new NuGet package
**Storage**: PostgreSQL (hosts, generations, account, orders, challenges, node status)
**Testing**: xUnit; loopback TLS; fake ACME handler; Pebble + pebble-challtestsrv lab; Playwright
**Target Platform**: Linux containers; multiple replicas
**Project Type**: Modular monolith; hosted worker in the web application; library used by `MailHost`
**Performance/Scale**: Handshake selection allocation-light and in memory; design for 1,000 hosts (**Proposed default (review)**)
**Constraints**: Disabled by default; no secret logging; 64 KiB admin body; admin ingress allowlist

## Constitution Check

- [x] Domain boundaries are preserved.
- [x] TDD and integration coverage are planned.
- [x] Tenant isolation and deny-by-default behavior are covered.
- [x] Secret privacy and retention are addressed.
- [x] Retries, uncertain outcomes and deployment evidence are explicit.
- [ ] Specs, ADR and docs are synchronized as phases land (one TLS lifecycle ADR is required).

## Design and Research

### Certificate source contract (shared, consumed by 004 and 009)

`src/backend/Business/Mail/Certificates/ICertificateSource.cs`:

```csharp
public enum CertificateUsage { Web, Mx, Submission, Imap }

public sealed record ServerCertificate(string HostName, SslStreamCertificateContext Context,
    string Generation, DateTimeOffset NotBefore, DateTimeOffset NotAfter);

public interface ICertificateSource
{
    // Memory only and non-blocking. serverName is untrusted; null or unknown selects the
    // configured default host of that usage. Null only when nothing is loaded.
    ServerCertificate? Select(CertificateUsage usage, string? serverName);
}
```

`Infrastructures/Certificates` supplies `FileCertificateSource`, `PostgresCertificateSource`, a composite chosen per host, `TlsServerOptions.Create(source, usage)` (callback returning `SslServerAuthenticationOptions`, TLS 1.2+, ALPN supplied by the listener) and `AddCertificateSource(IServiceCollection, IConfiguration)`. Consumers call `Select` per handshake and never cache or dispose the result. Snapshots are replaced atomically; old contexts are released by garbage collection, not disposed while in use. STARTTLS listeners use the same options after the upgrade command.

### Modes and configuration

```text
Certificates:Enabled                       false
Certificates:Hosts:N:{HostName,Usages,Source=File|Acme,CertificatePath,KeyPath,KeyPasswordPath,DefaultFor}
Certificates:ReloadSeconds                 60
Certificates:WrappingKeyId / WrappingKeyBase64
Certificates:Acme:{Enabled,DirectoryUrl,Contact,AgreeTermsOfService,DirectoryCaPath,
                   EabKeyId,EabHmacKey,Profile,DelegationZone}
Certificates:Export:{Enabled,Directory}
```

Platform host names come from `MailPlatform:{Web,Mx,Submission,Imap}HostName` (defined by 005); an explicit `Certificates:Hosts` entry overrides source and paths. File mode polls content hashes, which also covers Kubernetes secret symlink swaps; symlinks are accepted only when they resolve inside the configured mount.

### ACME client: in-house

`Infrastructures/Certificates/Acme/`: `AcmeClient`, `JwsSigner` (ES256 account key; HS256 for EAB), `AcmeCsr`, `AriCertificateId`, typed problem details.

Decision: implement in-house rather than add a library. The needed subset of RFC 8555 and RFC 9773 is small and builds on BCL primitives; durable resumable orders, multi-replica leases and our key custody need control of each step, which all-in-one libraries (file or Kestrel integrated) do not give; the known .NET options (Certes, LettuceEncrypt, ACMESharpCore) are archived or thinly maintained. Re-check their state when the ADR is written. Cost: we own JWS correctness and protocol changes; Pebble covers this with nonce rejection and strict validation.

Protocol rules: HTTPS only, no redirects, all resource URLs on the directory's host, 1 MiB response limit, bounded polling honoring `Retry-After`, up to five `badNonce` retries, POST-as-GET, `replaces` on ARI renewals, optional order `profile`.

### Lifecycle

```text
host: pending -> issuing -> active -> renewing -> active
                    \-> failed (backoff)            held (after rollback) / released
order: created -> authorizing -> finalizing (key already persisted) -> downloaded -> validated -> activated | failed
generation: staged -> active -> superseded | revoked | rejected
```

- The worker claims due hosts with `FOR UPDATE SKIP LOCKED` and a lease ID; every write checks the lease (fencing). Account creation is unique per directory.
- Resume uses the stored order URL: a finalized order is downloaded, not reordered.
- Renewal time: random instant in the ARI window (checked every 12 hours or per `Retry-After`), else at two thirds of lifetime (half under 10 days).
- Backoff: 1 min, 5 min, 30 min, 2 h, then every 6 h; at most 4 failed validations per host per hour. Staging is documented for first setup.
- Preflight before ordering: CAA allows the CA identity; tenant hosts resolve through the expected CNAME.

### Activation and rollback

Validate → insert `staged` → swap the host's active generation and `NOTIFY rystem_certificates` in one transaction. Sources reload on `LISTEN` with a 60-second poll fallback and write node status (node ID, usage, host, generation, error category). Rollback repoints to the previous valid generation and sets `held`. A node that cannot load keeps its last good certificate; nothing is rolled back automatically. Revocation for key compromise marks the generation, orders a replacement immediately and calls ACME `revokeCert`.

### Challenges

- **HTTP-01**: pending tokens in PostgreSQL; `GET /.well-known/acme-challenge/{token}` on the application matches token and `Host`. The public edge gets a port 80 server that proxies only this path and returns 404 otherwise. Existing admin ingress is unchanged.
- **DNS-01**: `IDnsChallengePublisher` from 005 (which uses `IDnsZoneProvider`): publish, wait for authoritative visibility, answer, remove in all outcomes. A reaper removes leftovers.
- **Delegation**: for a host without a connected zone, the tenant or operator creates once `_acme-challenge.{host} CNAME {random-id}.{DelegationZone}`; the random ID is stored per tenant and host. The service verifies the CNAME before ordering.
- **Choice**: DNS-01 when an authorized zone or verified delegation exists, else HTTP-01. Mail hosts on addresses other than the web edge need DNS-01 (or the operator forwards port 80 for them).

### Custody and persistence

AES-256-GCM envelope like `DkimKeyProtector`; associated data = format label, wrapping key ID, owner, host ID, generation or account ID, public key hash. Slot `CertificateWrappingKey` in `VersionedKeyVaultSecrets`. Tables `tls_hosts`, `tls_generations`, `tls_acme_accounts`, `tls_acme_orders`, `tls_http_challenges`, `tls_delegations`, `tls_node_status`, `tls_audit`, RLS for tenant rows. Two restricted roles: `PostgresCertificateLifecycle` (worker functions) and `PostgresCertificateReader` (active material for the caller's usage only). Both are cross-tenant trusted infrastructure. Migration duties as in 005.

### Web edge export

NGINX cannot call .NET, so `CertificateFileExporter` writes `generations/{id}/hosts/{host}/{fullchain.pem,privkey.pem}` and an SNI map, then atomically switches `current`; a small watcher in the edge container runs `nginx -t && nginx -s reload`. Keys are `0640` with a shared group (**Proposed default (review)**). Operator file mode for a single host keeps using the existing mounted `/tls` layout.

### Alerting and visibility

State transitions produce audit rows, `certificate.issuance_failed|expiring|critical|expired|node_stale` events (mail event outbox, 003; platform hosts under the platform organization) and aggregate metrics through the existing exporter without host labels. Admin API, GET/POST only:

| Scope | Routes |
|---|---|
| Platform | `GET /api/admin/platform/certificates`, `GET …/{id}`, `POST …/{id}/renew`, `…/{id}/rollback`, `…/{id}/resume`, `…/{id}/revoke` |
| Tenant | `GET/POST /api/admin/email/hostnames`, `POST …/{id}/retry`, `…/{id}/release` |

Portal: platform "Certificates" section; tenant host list inside the domain panel with required CNAME and delegation records.

## Project Structure

```text
src/backend/Domains/Mail/Certificates/
src/backend/Business/Mail/Certificates/
src/backend/Infrastructures/Certificates/{,Acme/}
src/backend/Infrastructures/Administration/AdministrationMigration<next>.cs
src/backend/Applications/Email/CertificateEndpoints.cs
src/backend/Applications/Email/AcmeChallengeEndpoints.cs
src/backend/Applications/Email/CertificateConfiguration.cs
src/backend/Applications/Email/CertificateLifecycleHostedService.cs
src/backend/Applications/Email/CertificateMonitorHostedService.cs
infra/azure/network/web-certificates.tf
infra/azure/network/tests/web-certificates.tftest.hcl
src/frontend/CertificatePanel.tsx
src/frontend/HostnamePanel.tsx
deploy/nginx/nginx.conf
tools/acme/
tools/containers/tls_reload_watch.sh
tests/backend/Domains.Tests/
tests/backend/Applications.Tests/
```

**Structure Decision**: Paths above; no new `MailHost` role. The lifecycle worker is an opt-in hosted service with runtime profile `CertificateLifecycle`.

## Risks and Rollback

- Bad activation can stop all TLS: validation before switch, last-good memory, manual rollback.
- CA rate limits: staging first, backoff, ARI.
- Loss of the wrapping key: reissue all ACME certificates; documented in backup/restore.
- Compromised listener holds its usage's keys; restricted role limits other usages only.
- Feature rollback: switch hosts to `File` source and disable ACME; data stays.

## Complexity Tracking

| Exception | Reason | Simpler alternative rejected because |
|---|---|---|
| In-house ACME client | Durable multi-replica control and custody | Existing libraries are weakly maintained or single-node |
| Keys in PostgreSQL | Stateless replaceable nodes (ADR 0252) | Local files diverge across replicas |
| File exporter and watcher | NGINX is the web edge (ADR 0001) | It cannot consume the .NET source |
