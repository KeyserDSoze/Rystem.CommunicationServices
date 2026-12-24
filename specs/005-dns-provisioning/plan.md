# Implementation Plan: Tenant DNS provisioning

**Branch**: `main` | **Feature Directory**: `specs/005-dns-provisioning` | **Date**: 2026-12-24 | **Spec**: [spec.md](./spec.md)

## Summary

Compute a desired record set per domain in `Domains`, expose it with manual verification first, then add a bounded `IDnsZoneProvider` port with four adapters, a plan/apply/rollback workflow persisted in PostgreSQL, drift detection and the ACME challenge facility consumed by feature 006.

## Delivery order

1. **MVP**: desired records (ownership, SPF, return-path MX, DKIM, DMARC) → guided portal setup with verification → provider port and Azure DNS → connections → one-click preview/apply.
2. **Later**: Cloudflare, Route 53, Google → rollback and drift → challenges and operator zones → inbound/mailbox records and MTA-STS.

## Technical Context

**Language/Version**: .NET 11; SDK selected by `global.json`
**Primary Dependencies**: DnsClient and `Azure.Identity` (existing), `Azure.ResourceManager.Dns` (MVP); later `HttpClient` for Cloudflare, `AWSSDK.Route53`, `Google.Apis.Dns.v1` (**Proposed default (review)**: official SDKs where they exist; each accepts an injected HTTP handler for tests)
**Storage**: PostgreSQL with row-level security
**Testing**: xUnit (`tests/backend/Domains.Tests`, `tests/backend/Applications.Tests`), Playwright (`src/frontend/tests`), Python route contract (`tools/containers`)
**Target Platform**: Linux containers; on-premises, Kubernetes and clouds
**Project Type**: Modular monolith, admin REST API, hosted worker, portal
**Performance/Scale**: Preview within 20 s (the admin proxy read timeout is 25 s); at most 64 changes per plan and 100 domains per tenant (existing limit)
**Constraints**: Disabled by default; no secret logging; 64 KiB admin request body; admin ingress allowlist

## Constitution Check

- [x] Domain boundaries are preserved.
- [x] TDD and integration coverage are planned.
- [x] Tenant isolation and deny-by-default behavior are covered.
- [x] Secret privacy and retention are addressed.
- [x] Uncertain outcomes and retries are explicit.
- [ ] Specs, ADR and docs are synchronized as phases land (one DNS provisioning ADR is required).

## Design and Research

### Desired record set

Pure rules in `Domains/Mail/Dns`. Inputs: domain registration, DKIM public keys with lifecycle, the output of feature 002's `Domains/Mail/SenderDnsRequirements` (transport kind, return-path mode, platform delivery settings such as SPF include host, bounce host and return-path label), `DomainMailCapabilities` (inbound, submission, IMAP, autodiscovery, MTA-STS), platform host settings and per-domain DNS settings. 002 decides what sending needs; 005 composes, verifies, merges and publishes it.

| Purpose | Owner name | Type and value | Condition |
|---|---|---|---|
| Ownership | `_rystem-verification.D` | TXT from registration | always |
| MX | `D` | MX `10 {MxHostName}.` | inbound enabled |
| SPF | `D` (relay, sender mode) or `{label}.D` (aligned, direct) | TXT from 002 requirements | verified |
| Return-path MX | `{label}.D` | MX to the platform bounce host | aligned or direct (002) |
| DKIM | `s{keyId}._domainkey.D` | TXT `DkimPublicKey.TxtValue` | key pending, active or retiring |
| DMARC | `_dmarc.D` | TXT `v=DMARC1; p=none` | verified, none present |
| MTA-STS | `_mta-sts.D` | TXT `v=STSv1; id={policyId}` | inbound and MTA-STS |
| MTA-STS host | `mta-sts.D` | CNAME `{WebHostName}.` | inbound and MTA-STS |
| TLS-RPT | `_smtp._tls.D` | TXT `v=TLSRPTv1; rua=mailto:{address}` | address supplied |
| Submission (RFC 6186/8314) | `_submissions._tcp.D`, `_submission._tcp.D` | SRV `0 1 465 {host}.`, `0 1 587 {host}.` | submission |
| IMAP | `_imaps._tcp.D` | SRV `0 1 993 {host}.` | IMAP |
| Plain IMAP not offered | `_imap._tcp.D` | SRV `0 0 0 .` | IMAP |
| Autoconfig | `autoconfig.D` | CNAME `{WebHostName}.` | autodiscovery |
| Autodiscover | `autodiscover.D`, `_autodiscover._tcp.D` | CNAME, SRV `0 0 443 {host}.` | autodiscovery |
| ACME | `_acme-challenge.{host}` | TXT digest | requested by 006 only |

Ports and autoconfig/autodiscover documents are owned by feature 009; values above are **Proposed default (review)** until 009 confirms them.

Platform host settings for later records (shared with 006, 004, 009): `MailPlatform:WebHostName`, `MxHostName`, `SubmissionHostName`, `ImapHostName`. SPF, bounce host and return-path label come from 002's platform delivery settings, not from a second configuration. A missing setting makes the dependent record `not configured`, never guessed.

### Conflict rules

| Observed | Result |
|---|---|
| Nothing at name/type | `create` |
| Desired value present | `satisfied` (not owned unless in ledger) |
| Other TXT values at name, unrelated | `add value`, others preserved |
| One SPF containing required mechanisms | `satisfied` |
| One SPF lacking them | `replace`, approval required; merged before `all` |
| Multiple SPF, `redirect=`, unparsable, over lookup limit | `manual` |
| MX to another host, or null MX | `replace` whole set, approval required |
| DMARC present | `satisfied` or `manual`, never written |
| Different value on our DKIM selector | `blocked` |
| CNAME where another type is needed, or the reverse | `blocked` |
| Alias, proxied, weighted or routing-policy set | `blocked` |
| Owned value no longer desired | `remove` (MX removal needs approval; DKIM only when revoked) |

### Contracts

`src/backend/Business/Mail/Dns/`:

```csharp
public enum DnsRecordType { A, Aaaa, Cname, Mx, Txt, Ns, Ptr, Srv, Caa, Tlsa }  // Srv, Caa, Tlsa are later
public sealed record DnsRecordKey(string Name, DnsRecordType Type);        // ASCII lower-case, no trailing dot
public sealed record DnsRecordSet(DnsRecordKey Key, int Ttl, IReadOnlyList<string> Values,
    string? Version, bool Unmanaged);                                      // TXT values are unsplit logical strings
public sealed record DnsSetChange(DnsRecordKey Key, int Ttl, IReadOnlyList<string> Add,
    IReadOnlyList<string> Remove, DnsRecordSet? Expected);
public enum DnsProviderStatus { Success, Unauthorized, ZoneNotFound, Conflict, RateLimited, Unavailable, Uncertain }

public interface IDnsZoneProvider : IDisposable   // one authorized zone, bounded to allowed names and types
{
    string ZoneName { get; }
    Task<DnsZoneInfo> CheckAccessAsync(CancellationToken ct);              // zone name, name servers
    Task<DnsReadResult> ReadAsync(IReadOnlyCollection<DnsRecordKey> keys, CancellationToken ct);
    Task<DnsApplyResult> ApplyAsync(IReadOnlyList<DnsSetChange> changes, CancellationToken ct); // result per change
}

public sealed record DnsZoneScope(Guid OwnerTenantId, bool Operator);
public interface IDnsZoneResolver
{
    Task<IDnsZoneProvider?> OpenForNameAsync(DnsZoneScope scope, string name, CancellationToken ct);
}

public interface IDnsChallengePublisher           // consumed by 006
{
    Task<DnsChallengeResult> PublishAsync(DnsZoneScope scope, string recordName, string value, CancellationToken ct);
    Task<bool> IsVisibleAsync(Guid challengeId, CancellationToken ct);     // queries authoritative servers
    Task RemoveAsync(Guid challengeId, CancellationToken ct);
}

public enum DnsLookupStatus { Ok, NoData, NxDomain, Unavailable }
public sealed record DnsAnswer(string Value, int Ttl, int? Preference = null);   // Preference for MX
public sealed record DnsLookupResult(DnsLookupStatus Status, IReadOnlyList<DnsAnswer> Answers,
    string CanonicalName, bool Authenticated);
public interface IDnsLookup                       // shared with 002 and 004; no second DNS port
{
    Task<DnsLookupResult> LookupAsync(string name, DnsRecordType type, CancellationToken ct);
}
public interface IDomainMailCapabilities          // implemented by 004/009; default: none enabled
{
    Task<DomainMailCapabilities> GetAsync(Guid tenantId, Guid domainId, CancellationToken ct);
}
```

`ITransportSelector` and `SenderDnsRequirements` (002) supply the sending records. Until 002 phase 7 lands, only the relay `sender` case exists: SPF on `D` with an operator-configured include. 002's `SenderReadinessService` remains the submission gate; this feature does not add a second one.

### Shared DNS lookup

`IDnsLookup` uses the operator resolver of ADR 0015 and is implemented by `DnsDomainResolver`; the existing TXT-only `IDomainDns` is unchanged.

- `Ok` has at least one answer; `NoData` means the name exists without that type; `NxDomain` means it does not exist; `Unavailable` is a temporary failure (timeout, SERVFAIL including DNSSEC bogus, REFUSED, truncation not recovered over TCP). Callers must not treat `Unavailable` as absence.
- CNAMEs are followed for any other requested type, at most 8 hops (**Proposed default (review)**); a loop or excess is `Unavailable`. `CanonicalName` is the final owner; only records on the chain are accepted. A `Cname` query does not follow.
- `Authenticated` is true only when every response used has the AD flag and not CD, from the trusted validating resolver; it is not local DNSSEC validation. The lookup reports it and never filters on it: callers apply their own policy (record verification here keeps honoring `EmailDns:RequireAuthenticatedData`; DANE requires it).
- PTR takes the `in-addr.arpa` / `ip6.arpa` name, built by a helper beside the port.
- MVP types: A, AAAA, CNAME, MX, TXT, NS, PTR. Later: SRV and CAA (this feature), TLSA (added by 002 with DANE). PTR and TLSA are lookup-only; zone providers never write them.

### Provider adapters

| Provider | Credential | Minimum permission | Write semantics | Notes |
|---|---|---|---|---|
| Azure DNS (MVP) | user-assigned managed identity (no secret), or tenant ID, client ID, secret; zone resource ID | DNS Zone Contributor on the zone | per record set with `If-Match` / `If-None-Match` | relative names, `@` apex, TXT segment arrays, public zones only |
| Cloudflare | API token | Zone Read + DNS Edit on one zone | per record by ID; re-read before write | `proxied=false`; ownership comment is advisory |
| Route 53 | access key, secret, hosted zone ID | list/change/get on that zone and `GetChange` | atomic change batch; `DELETE`+`CREATE` as compare-and-swap | trailing dots, quoted TXT, reject alias sets |
| Google Cloud DNS | service-account JSON, project, zone | DNS admin on the managed zone (else dedicated project) | atomic `changes.create` | ignore `token_uri` from JSON; fixed endpoints |

### Azure DNS (MVP)

The zone resource ID is parsed strictly (`/subscriptions/{guid}/resourceGroups/{name}/providers/Microsoft.Network/dnsZones/{zone}`); ARM and Entra endpoints are fixed (public cloud). Managed identity uses `ManagedIdentityCredential` with `EmailDns:Provisioning:AzureDns:ManagedIdentityClientId`, as `VersionedKeyVaultSecrets` does, never `DefaultAzureCredential`. `email_dns_zone_grants` holds platform-administrator assignments (unique zone resource → one tenant), checked at connection creation and again at every preview and apply. The identity cannot reach zones in another organization's Azure directory; those tenants use a service principal. Terraform (`infra/azure/network/dns-provisioning.tf`) creates the identity, assigns DNS Zone Contributor on listed zone IDs only and attaches it to the administration workload; outbound access to `management.azure.com` and `login.microsoftonline.com` is required.

Platform-administrator routes: `GET`/`POST /api/admin/platform/dns/zone-grants`, `POST /api/admin/platform/dns/zone-grants/{id}/revoke`, with a small platform panel.

Test strategy: one `DnsZoneProviderContractTests` base class runs the same behaviors (create, add/remove value preserving others, conditional conflict, long TXT, apex, SRV/MX encoding, pagination, 401/403, 404, 429, 5xx, timeout after write) against the in-memory fake and each adapter backed by a stateful fake `HttpMessageHandler`. Request/response fixtures live in `tests/backend/Applications.Tests/Fixtures/Dns/{provider}/`, hand-written from provider API documentation with synthetic identifiers. Recorded captures from external acceptance replace or confirm them after sanitization. Tests never require a real account.

### Credential protection

Managed-identity connections store no secret. For secrets, `DnsCredentialProtector` follows `DkimKeyProtector`: versioned AES-256-GCM envelope, random nonce, associated data = format label, wrapping key ID, tenant, connection, provider, zone. Configuration `EmailDns:Provisioning:WrappingKeyId` / `WrappingKeyBase64`; add slot `DnsCredentialWrappingKey` to `VersionedKeyVaultSecrets`. Key separate from the DKIM and certificate keys.

### Persistence

Tables: `email_dns_connections`, `email_dns_zone_grants`, `email_dns_consents`, `email_dns_domain_settings`, `email_dns_plans`, `email_dns_operations`, `email_dns_owned_values`, `email_dns_observations`, `email_dns_challenges`, `email_dns_audit`, `email_dns_provider_budget`. All tenant-keyed with RLS. Operator zones are rows of the platform organization flagged `operator`. A new restricted role `ConnectionStrings__PostgresDnsProvisioning` uses only `rystem_dns_provision_*` security-definer functions (claim with lease, complete, observe, challenge). Each migration also updates `TenantDatabase.ValidateAsync`, `RuntimeDatabaseGuard`, `RestoredDatabaseVerification` and `docs/database-runtime.md`. Plans and operations are retained 90 days (**Proposed default (review)**); owned values for as long as they are owned.

### Operation states

`plan (previewed, expires) -> operation pending -> applying -> applied | partially_applied | conflict | failed | uncertain`. A lease-expired `applying` operation is re-read and reconciled, never blindly replayed. Public propagation is a separate per-record observation. Rollback creates a new plan referencing the source operation.

### Admin API

All under existing session, CSRF and route allowlist; GET/POST only; list queries accept `limit`/`after` only.

| Method | Path (under `/api/admin/email`) |
|---|---|
| GET | `/domains/{id}/dns` (records and last observation) |
| POST | `/domains/{id}/dns/verify`, `/domains/{id}/dns/settings`, `/domains/{id}/dns/plans` |
| POST | `/domains/{id}/dns/plans/{planId}/apply` (body: approved change IDs) |
| GET | `/domains/{id}/dns/operations`, `/domains/{id}/dns/operations/{operationId}` |
| POST | `/domains/{id}/dns/operations/{operationId}/rollback` (returns a plan) |
| GET, POST | `/dns/connections` |
| POST | `/dns/connections/{id}/check`, `/dns/connections/{id}/credential`, `/dns/connections/{id}/revoke` |

Operator zones use the same shapes under `/api/admin/platform/dns/connections` with `PlatformPolicy`. New routes must be added to `deploy/nginx/admin-nginx.conf` and pass `tools/containers/test_admin_route_contract.py`.

### Portal (central to the MVP)

`DomainSetupPanel` in the Domains section is a stepper: ownership → DKIM key → DNS records → activate DKIM → sender address → ready to send. Step state is derived from existing domain, DKIM and sender data plus the last check; nothing is stored in the browser. `DnsRecordsPanel` renders each record as a card (copy buttons, status, reason, expected and observed value, remedy), with "Re-check" and, when a connection covers the domain, "Apply with {provider}" leading to preview, approvals and confirmation. `navigator.clipboard` is used without a new dependency, with selectable text as fallback. Layout works on narrow screens, light/dark, English and Italian. Later: rollback controls and the platform section "Platform DNS". The tenant section "DNS connections" is MVP; secret fields are cleared after submit.

`POST /domains/{id}/dns/verify` is a read-only observation returning per-record `status`, `reason`, `expected`, `observed`, `checkedAt`. The portal calls the existing ownership and DKIM verify endpoints to record proofs. A re-check reserves two attempts of the existing manual DNS budget, as diagnostics does, and performs at most 10 lookups (**Proposed default (review)**). Observations are not persisted until drift detection (later). The observed value is new behavior compared with the existing diagnostics, which return no raw DNS strings.

Reason codes: `not_found`, `value_mismatch`, `multiple_records`, `cname_conflict`, `name_doubled`, `quoted_value`, `dns_unavailable`, `not_configured`; for SPF and DMARC also `spf_include_missing`, `spf_invalid`, `spf_redirect`, `spf_too_many_lookups`, `spf_allows_all`, `dmarc_invalid`. A value the platform cannot compute yet has status `not_configured`.

### MTA-STS policy

`GET /.well-known/mta-sts.txt` on host `mta-sts.D` serves the policy (`version`, `mode`, `mx: {MxHostName}`, `max_age`) only for domains with MTA-STS enabled; other hosts receive 404. The `id` changes whenever the content changes. The public edge proxies exactly this path; the certificate comes from 006.

### Events

`dns.drift_detected`, `dns.drift_resolved`, `dns.operation_completed`, `dns.connection_invalid` are written to the mail event outbox (003) when available; until then they appear in admin state and audit only.

### Rejected alternatives

- Generic "upsert zone" from the desired set: would delete or overwrite foreign values.
- Trusting provider tags for ownership: not available on all providers.
- One multi-cloud DNS library: hides conditional-write differences.

## Project Structure

```text
src/backend/Domains/Mail/Dns/
src/backend/Business/Mail/Dns/
src/backend/Infrastructures/Dns/{Cloudflare,AzureDns,Route53,GoogleCloudDns}/
src/backend/Infrastructures/Administration/AdministrationMigration<next>.cs
src/backend/Applications/Email/DnsProvisioningEndpoints.cs
src/backend/Applications/Email/MtaStsEndpoints.cs
src/backend/Applications/Email/DnsProvisioningConfiguration.cs
src/backend/Applications/Email/DnsProvisioningHostedService.cs
infra/azure/network/dns-provisioning.tf
infra/azure/network/tests/dns-provisioning.tftest.hcl
src/frontend/DomainSetupPanel.tsx
src/frontend/DnsRecordsPanel.tsx
src/frontend/DnsConnectionPanel.tsx
tests/backend/Domains.Tests/
tests/backend/Applications.Tests/
src/frontend/tests/dns.spec.ts
```

**Structure Decision**: Paths above; no new project. `MailHost` is not involved.

## Risks and Rollback

- Wrong MX/SPF writes affect live mail: preview, approvals, conditional writes, rollback.
- Credential theft gives zone control: scoped credentials, dedicated key, write-only API, revocation; a compromised backend can still use stored credentials.
- Provider documentation fixtures may differ from real behavior: external acceptance gates support claims.
- Feature rollback: disable `EmailDns:Provisioning:Enabled`; manual mode remains; records and data are not deleted.

## Complexity Tracking

| Exception | Reason | Simpler alternative rejected because |
|---|---|---|
| Managed identity plus service principal | Azure MVP decision | A secret-only path discards a secretless option; identity-only cannot serve zones in other directories |
| Four provider adapters and SDKs | Product decision (ADR 0252) | A single provider does not meet scope |
| Durable plan/operation model | Restart safety and uncertain outcomes | Synchronous writes lose state on failure |
