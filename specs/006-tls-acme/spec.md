# Feature Specification: TLS certificates and ACME lifecycle

**Feature Directory**: `specs/006-tls-acme`
**Created**: 2026-12-24
**Status**: Draft — no implementation of the lifecycle; existing staging helpers only
**Input**: User-approved scope (ADR 0250, ADR 0252): operator-provided certificates or automated ACME, for the web edge and mail hosts; DKIM stays separate. Product owner decision 2026-12-24: the MVP runs on Azure. Product owner decision 2026-12-24 (access): Azure Container Apps ingress with free managed certificates, portal behind an operator IP allow list, no Application Gateway and no VPN

Items marked **Proposed default (review)** are chosen so work can proceed; see [Open decisions](#open-decisions-oq-011).

## Release scope

The product owner's MVP runs on Azure and is: an admin portal to configure domains, DNS and everything else; REST sending from several sender addresses, through a relay or directly; and mail that recipients see as legitimate and secure. It has no submission or IMAP listener. Feature [007](../007-deployment/spec.md) publishes the API through Azure Container Apps ingress, restricts the portal to operator addresses, and, for direct delivery, runs a bounce listener (`mx` role, return-path domain only).

| Scope | Stories | Content |
|---|---|---|
| **MVP, relay** | 006-US-01 | Certificates issued and renewed by Azure for the public API and the allow-listed portal, expiry visibility |
| **MVP, direct delivery** | 006-US-02 | The certificate source with operator files, used by the bounce listener for STARTTLS |
| **Later** | 006-US-03–06 | In-house ACME, automated renewal and rollback, DNS-01, tenant host names, submission and IMAP host certificates |

## User Scenarios & Testing

### User Story 1 — Trusted HTTPS for the Azure MVP (MVP, Priority: P1) [006-US-01]

As a platform operator, I want trusted API and portal certificates that Azure issues and renews, visible before they expire.

**Why this priority**: Needed by the MVP and the least to operate within the chosen Azure access architecture.

**Independent Test**: Offline Terraform and probe tests; on a live deployment check both host names with an independent TLS client and bind a custom API name.

**Acceptance Scenarios**

1. **006-AC-01** **Given** a deployment, **when** the API is called publicly or the portal is opened from an allowed address, **then** each presents a trusted certificate, TLS 1.2 or newer, the edge verifies the application's TLS and no plaintext is offered outside the environment.
2. **006-AC-02** **Given** a custom API name whose DNS records are published, **when** the installation completes, **then** the name is served with a free managed certificate that Azure renews without redeployment; the internal backend certificate is renewed by the installer before expiry.
3. **006-AC-03** **Given** a configured host name whose served certificate is near expiry, invalid or unreachable, **when** a platform administrator opens Certificates, **then** host, expiry and level are shown and an aggregate metric reflects it.

### User Story 2 — Use operator-provided certificates on mail listeners (MVP with direct delivery, Priority: P1) [006-US-02]

As a platform operator, I want listeners to use certificate files I manage and pick up replacements without restart.

**Why this priority**: The bounce listener of the direct-delivery MVP uses it (004-FR-006); it also serves private CAs and existing tooling, and is the source used by all later listeners.

**Independent Test**: Open loopback TLS listeners with two host names, connect with and without SNI, replace the files and confirm new connections receive the new certificate while existing ones continue.

**Acceptance Scenarios**

1. **006-AC-04** **Given** valid files for several hosts, **when** a client sends SNI, **then** the matching certificate and chain are served; unknown or absent SNI gets the listener's default host certificate.
2. **006-AC-05** **Given** files are replaced, **when** the reload interval passes, **then** new handshakes use the new certificate without restart.
3. **006-AC-06** **Given** an invalid replacement (wrong key, name, expired, broken chain), **when** reload runs, **then** the last good certificate stays in use and an error state is visible.

### User Story 3 — Issue certificates automatically (Later, Priority: P1) [006-US-03]

As a platform operator, I want the service to obtain certificates from an ACME CA for configured host names.

**Why this priority**: Core automated mode agreed in scope.

**Independent Test**: Against Pebble, register an account, complete HTTP-01, obtain a certificate and serve it from a loopback listener.

**Acceptance Scenarios**

1. **006-AC-07** **Given** ACME enabled with accepted terms, **when** a host has no certificate, **then** one is ordered, validated, checked and activated.
2. **006-AC-08** **Given** a bad nonce, rate limit, failed validation or CA outage, **when** ordering, **then** retries are bounded and backed off and the current certificate is untouched.
3. **006-AC-09** **Given** two or more replicas, **when** a host is due, **then** only one performs the order; after a crash another resumes without losing the key or creating duplicate orders unnecessarily.

### User Story 4 — Renew, activate, roll back and alert (Later, Priority: P1) [006-US-04]

As a platform operator, I want renewals to happen ahead of expiry, activate safely on every node, be reversible, and warn me when they do not.

**Why this priority**: Certificate lifetimes are shrinking; unattended expiry stops mail and the portal.

**Independent Test**: With a controlled clock and two source instances, renew, observe both load the new generation, roll back, then force failures and observe alerts.

**Acceptance Scenarios**

1. **006-AC-10** **Given** a certificate inside its renewal window, **when** the scheduler runs, **then** a new certificate with a new key is activated and nodes report it.
2. **006-AC-11** **Given** an activated certificate causing problems, **when** the operator rolls back, **then** the previous valid generation serves and automatic renewal for that host is held until resumed.
3. **006-AC-12** **Given** renewal keeps failing, **when** remaining life crosses warning and critical thresholds, **then** one alert per transition appears in admin views, metrics and events.

### User Story 5 — Validate with DNS-01 (Later, Priority: P2) [006-US-05]

As a platform operator, I want certificates for hosts that do not serve HTTP, such as MX, submission and IMAP.

**Why this priority**: Mail hosts may not be reachable on port 80.

**Independent Test**: Against Pebble and its DNS test server, issue through a fake `IDnsZoneProvider`, directly and through CNAME delegation, and confirm challenge cleanup.

**Acceptance Scenarios**

1. **006-AC-13** **Given** an authorized zone or delegation, **when** issuing, **then** the challenge is published, confirmed visible, validated and removed, also after failure.

### User Story 6 — Tenant host names (Later, Priority: P2) [006-US-06]

As a tenant administrator, I want `mta-sts`, autoconfiguration and optional mail aliases under my domain to have valid certificates, and to see their state.

**Why this priority**: MTA-STS and client autoconfiguration require HTTPS under the tenant domain.

**Independent Test**: Enable a host under a verified domain, issue, then release or unverify the domain and confirm it stops.

**Acceptance Scenarios**

1. **006-AC-14** **Given** a verified domain with correct CNAME, **when** a supported tenant host is enabled, **then** a certificate is issued and visible only to that tenant and the platform operator.
2. **006-AC-15** **Given** an unverified, foreign or platform name, **when** a tenant requests it, **then** the request is denied and no order is sent.

### Edge Cases

- Client sends no SNI (common for SMTP), IP literal, very long or non-ASCII SNI.
- Clock skew; certificate not yet valid; very short lifetimes (days); ARI window in the past.
- CA returns `rateLimited`, `badNonce`, `accountDoesNotExist`, `externalAccountRequired`, `caa`, `orderNotReady`, oversized or malformed responses.
- Crash between finalize and download; lease expiry mid-order; concurrent manual renew.
- CAA forbids the CA; host does not resolve to the platform; port 80 redirected or blocked; DNS propagation delay.
- Database unavailable at reload or at process start; wrapping key missing or wrong.
- Key compromise; domain released or tenant suspended with an active certificate.

## Requirements

### Functional Requirements

MVP (relay): FR-005, 023 (monitored hosts only), 025 and 027–030; FR-021 limited to level display and metric with the externally managed thresholds. MVP (direct): FR-001–005 and 007 for the MX usage. All others are Later.

**MVP on Azure**

- **006-FR-027**: Public web certificates MUST be issued and renewed by Azure: the platform certificate for platform host names and a free managed certificate for a custom API name. The internal edge-to-application certificate MUST be generated inside the network, held in Key Vault and referenced by pinned version. No private key appears in Terraform state inputs, images or logs.
- **006-FR-028**: A custom API name MUST keep the conditions of managed renewal (public ingress without IP restriction, CNAME directly to the app, `asuid` TXT record, CAA allowing `digicert.com`); apps with an IP allow list MUST NOT depend on a managed certificate. A rerun of the installation MUST renew the internal certificate within one year of expiry.
- **006-FR-029**: System MUST report validity and alert level of the certificate actually served on operator-configured host names, to platform administrators only. Probe targets MUST NOT come from tenant or request input.
- **006-FR-030**: Documentation MUST give certificate issuance, import, rotation, DNS and CAA steps for the Azure MVP and the bounce host.

**Certificate source**

- **006-FR-001**: System MUST provide one certificate source contract returning the current certificate by listener usage and SNI host name, used by every TLS listener, reloadable without restart, memory-only during the handshake.
- **006-FR-002**: A certificate MUST be validated before use: parsable chain, matching key, exact DNS SAN, server-authentication use, not a CA, currently valid, RSA ≥ 2048 or ECDSA P-256/P-384.
- **006-FR-003**: A failed load MUST keep the last good certificate. The system MUST NOT fall back to plaintext, a self-signed certificate or another tenant's certificate.
- **006-FR-004**: **Proposed default (review)**: an active certificate that expires keeps being presented (opportunistic SMTP stays encrypted) with a critical alert. A listener with no certificate at all for its default host MUST refuse to start when TLS is required.
- **006-FR-005**: Listeners MUST require TLS 1.2 or newer.

**Modes**

- **006-FR-006**: Each host name MUST be sourced either from operator files or from ACME; all automation is disabled by default.
- **006-FR-007**: Operator file mode MUST accept PEM chain and key (including output of the existing staging tools and Kubernetes secret mounts) and reload on change.
- **006-FR-008**: ACME MUST require explicit directory URL, contact and terms-of-service agreement; there is no default production CA.

**ACME**

- **006-FR-009**: System MUST implement RFC 8555 account registration (with external account binding), orders, authorizations, HTTP-01 and DNS-01, finalization, download and revocation, plus renewal information (RFC 9773).
- **006-FR-010**: HTTP-01 responses MUST be served by any replica only for a pending challenge of the requested host.
- **006-FR-011**: DNS-01 MUST use feature 005 bounded publication, including a delegation zone for hosts whose zone is not connected, and MUST clean up.
- **006-FR-012**: Account and certificate private keys MUST be generated by the service, encrypted at rest under a dedicated wrapping key, never exported by API, and separate from DKIM keys.
- **006-FR-013**: Each renewal MUST use a new key. **Proposed default (review)**: one host name per certificate; ECDSA P-256 for web hosts, RSA 2048 for mail hosts; no wildcards.
- **006-FR-014**: Orders MUST be durable and resumable; the key is persisted before finalization.

**Inventory and lifecycle**

- **006-FR-015**: The host inventory MUST include platform web, MX, submission and IMAP hosts and, per tenant domain, `mta-sts`, `autoconfig`, `autodiscover` when enabled and optional submission/IMAP aliases. MX aliases per tenant are not supported.
- **006-FR-016**: Tenant host names MUST be under a claimed, verified, enabled domain of that tenant, globally unique, limited in number, and stop renewing when that condition ends.
- **006-FR-017**: Renewal MUST follow the CA renewal window when offered, otherwise start when one third of the lifetime remains (one half for lifetimes under 10 days). No fixed day counts.
- **006-FR-018**: Activation MUST be an atomic generation switch after validation; nodes MUST reload within 90 seconds and report the generation loaded.
- **006-FR-019**: Operators MUST be able to roll back to the previous valid, unrevoked generation, hold and resume renewal, force renewal and revoke.
- **006-FR-020**: Coordination across replicas MUST use PostgreSQL leases with fencing; no local state is required for correctness.
- **006-FR-021**: Alerts MUST be raised on issuance failure, expiry warning, critical and expired, and node not converged. **Proposed default (review)**: ACME warning below 1/4 lifetime, critical below 1/10; externally managed certificates (files or platform) warning below min(30 days, 1/2), critical below min(7 days, 1/4).
- **006-FR-022**: Order attempts MUST respect CA limits with exponential backoff and per-tenant budgets.

**Visibility and security**

- **006-FR-023**: Platform operators MUST see every host with source, state, validity, fingerprint, last attempt, error category and node convergence; tenants see only their own hosts.
- **006-FR-024**: Listeners MUST only be able to read key material for their own usage through a restricted database capability.
- **006-FR-025**: Logs, telemetry and API responses MUST NOT contain private keys, key authorizations, account secrets or raw CA responses.
- **006-FR-026**: CA connections MUST use HTTPS with validated trust, bounded sizes and timeouts and no redirects; a custom CA bundle MAY be configured.

### Key Entities

- **Certificate host**: Host name, usages, source, owner (platform or tenant/domain), state, hold flag.
- **Certificate generation**: Chain, encrypted key, validity, fingerprint, state (`staged`, `active`, `superseded`, `revoked`, `rejected`).
- **ACME account**: Directory, account URL, encrypted account key.
- **ACME order**: Durable issuance attempt with lease, URL and outcome.
- **Node status**: Which generation each running listener has loaded.

## Success Criteria

- **006-SC-000**: (MVP) Portal and API on Azure pass an independent TLS check, public certificate renewal needs no redeployment, served expiry is visible in the portal, and (direct delivery) the bounce host offers STARTTLS with a valid certificate.
- **006-SC-001**: A listener changes certificate with no restart and no dropped established connection.
- **006-SC-002**: Issuance and renewal pass against Pebble for HTTP-01 and DNS-01, including injected errors.
- **006-SC-003**: Two replicas never activate conflicting generations or both order the same host.
- **006-SC-004**: Every simulated failure leaves the previous certificate serving and produces an alert.
- **006-SC-005**: Production use is claimed only after external acceptance with a public CA staging environment and independent TLS clients.

## Assumptions and Boundaries

- Public web certificates of the Azure MVP are managed by Azure and used by its ingress, not through the certificate source. That infrastructure belongs to feature 007.
- Private backend TLS (`BackendTls:*`, [ADR 0196](../../adr/0196-explicit-backend-tls.md)) and collector mTLS are unchanged.
- No client certificates, DANE/TLSA, TLS-ALPN-01, OCSP stapling or tenant-uploaded private keys (**Proposed default (review)**).
- `MailHost` listeners are built by features 004 and 009; this feature delivers the source they consume.
- The allow list of the administrative host must not be widened for certificate issuance; a custom portal name uses DNS-01 or files.
- DNS record publication and verification belong to feature 005.

## Azure MVP TLS path

Decided by the owner on 2026-12-24 (access through Container Apps ingress):

| Host | Certificate | Why |
|---|---|---|
| Public API, custom name | [Free managed certificate](https://learn.microsoft.com/en-us/azure/container-apps/custom-domains-managed-certificates), validated by CNAME | Public ingress without restrictions |
| Public API and portal, platform names | Platform certificate of `*.<environment>.azurecontainerapps.io` | Nothing to issue or renew |
| Portal, custom name | Not offered in GM-A | A managed certificate is neither issued nor renewed behind [IP restrictions](https://github.com/microsoft/azure-container-apps/issues/1542) |
| Edge to application | Internal CA and certificate created by the installer, in Key Vault | Loopback hop inside a replica |

Platform behavior must be re-checked at external acceptance.

## Existing Behavior and Gap

- The GM-A installation (`infra/azure/install`) uses platform and managed certificates and an internal backend certificate; the acceptance edges of `infra/azure/network` stay internal with pinned Key Vault certificate secrets ([ADR 0201](../../adr/0201-private-azure-admin-portal.md), [ADR 0214](../../adr/0214-native-azure-edge-secret-volumes.md)). There is no expiry view yet.
- Explicit private PFX listener with strict validation: `src/backend/Applications/Administration/PrivateBackendTls.cs` (loaded once, no reload).
- Edge NGINX references use static `/tls/edge.crt` and `edge.key`: `deploy/nginx/nginx.conf`, `deploy/nginx/admin-nginx.conf`.
- Offline staging, Certbot hook and rotation review: `tools/containers/stage_tls_generation.py`, `certbot_stage_hook.py`, `review_edge_rotation.py`, `check_admin_tls.py`; [`docs/admin-tls-renewal.md`](../../docs/admin-tls-renewal.md), [ADR 0213](../../adr/0213-offline-renewal-generation-staging.md), [ADR 0230](../../adr/0230-certbot-renewal-staging-hook.md), [ADR 0235](../../adr/0235-certbot-archive-and-publication-lock.md).
- Gap: no ACME client, scheduler, SNI selection, hot reload, shared custody, activation, rollback or expiry alerting.

## Open decisions (OQ-011)

| Topic | Proposed default (review) |
|---|---|
| MVP TLS path | **Decided (owner, 2026-12-24)**: platform and free managed certificates on Container Apps ingress; no application TLS changes |
| Azure platform-managed (free) certificates | **Decided**: used for a custom API name; not for the allow-listed portal |
| Bounce host certificate | Operator-provided file delivered from Key Vault to the mail VM |
| MVP expiry view | Probe of the served certificate, plus 007 Azure alerts; in-house ACME after MVP |
| Public CA | Operator-configured; documentation uses Let's Encrypt, staging first |
| Key custody | Encrypted in PostgreSQL with a dedicated wrapping key; no HSM/Key Vault signing |
| Certificate shape | One name each; no wildcard; ECDSA web, RSA mail |
| Expired certificate | Keep presenting, alert critical |
| Tenant hosts | `mta-sts`, `autoconfig`, `autodiscover`, optional `smtp`/`imap` aliases; no per-tenant MX name; max 8 per domain |
| Operator files for tenant hosts | Operator only; no tenant upload |
| Alert thresholds | As in 006-FR-021 |
| Retention | Keep current and previous generation keys; erase older keys after 30 days |
| Readiness | Certificate expiry does not fail `/api/ready` |

## Verification

| Scenarios | Evidence |
|---|---|
| 006-AC-01–03 (MVP) | Offline Terraform and installer tests, loopback probe tests, admin HTTP tests, Playwright, external acceptance |
| 006-AC-04–06 (MVP, direct) | Loopback `SslStream` tests with synthetic CA |
| 006-AC-07–09 | Fake ACME server tests, PostgreSQL concurrency tests, Pebble lab |
| 006-AC-10–12 | Controlled-clock scheduler and two-instance tests |
| 006-AC-13 | Fake zone provider and Pebble DNS lab |
| 006-AC-14–15 | Admin HTTP isolation tests, Playwright |
| Public CA and clients | External acceptance tasks |

See [plan](plan.md), [tasks](tasks.md), [005 DNS provisioning](../005-dns-provisioning/spec.md) and ADR [0252](../../adr/0252-in-house-mail-servers-and-platform-decisions.md).
