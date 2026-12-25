# Tasks: Tenant DNS provisioning

[Specification](spec.md) · [Plan](plan.md)

## Format

`[ ] T### [P?] [005-US-##] Description`

- Phases 0–5 and the MVP gate are the **MVP**; phases 6–8 are **Later**.
- Each phase ends green and can be committed on its own. Within a phase, add compiling stubs, then the tests, observe the expected failure, then implement.
- `<next>` is the next free migration number at implementation time.
- "Migration duties": update `PostgresAdministratorStore.cs` (`SchemaVersion`), `TenantDatabase.cs`, `RuntimeDatabaseGuard.cs`, `RestoredDatabaseVerification.cs`, `docs/database-runtime.md` and affected tests.

# MVP

## Phase 0 — Baseline and decisions (MVP)

- [x] T001 Record the current test baseline in `specs/evidenze.md` (not a Red phase).
- [x] T002 Confirm or change the OQ-005 proposed defaults in `specs/questioni-aperte.md`.
- [x] T003 Write the DNS provisioning ADR in `adr/` (next free number): consent, custody, ownership, conflicts, providers.

## Phase 0b — Shared DNS lookup port (MVP, lands first)

Depends on Phase 0 only. **It must land before 002 phase 7 (its T031–T036)**, which in turn precedes Phase 1 here; 002 (routing, readiness, preflight) and 004 (sender authentication) use this port and define none of their own. T010 and T012 keep their IDs because other features reference them.

- [x] T010 [P] [005-US-01] Add failing loopback-responder tests in `tests/backend/Applications.Tests/DnsLookupTests.cs`: A, AAAA, CNAME, MX, TXT, NS, PTR; CNAME following, loop and hop limit; NODATA, NXDOMAIN, SERVFAIL/timeout/truncation; authenticated flag.
- [x] T012 [005-US-01] Add `src/backend/Business/Mail/Dns/IDnsLookup.cs` and implement it in `src/backend/Infrastructures/Email/DnsDomainResolver.cs`, leaving `IDomainDns` behavior unchanged; register it in `src/backend/Applications/Program.cs`.

## Phase 1 — Desired records and planner (MVP, pure domain)

Consumes `SenderDnsRequirements` of 002 (its T031, T034); until it lands, compose the relay `sender` case only.

- [x] T004 [P] [005-US-01] Add failing tests composing ownership, DKIM and 002 sender requirements (SPF, return-path MX, DMARC) per transport mode and DKIM state in `tests/backend/Domains.Tests/DnsDesiredRecordsTests.cs` (005-AC-01, 03, 04, 21).
- [x] T005 [P] [005-US-03] Add failing SPF parse/merge tests in `tests/backend/Domains.Tests/SpfRecordTests.cs`.
- [x] T006 [P] [005-US-01] Add failing status and reason-code tests in `tests/backend/Domains.Tests/DnsRecordStatusTests.cs` (005-AC-02, 17).
- [x] T007 [005-US-03] Add failing conflict-matrix tests in `tests/backend/Domains.Tests/DnsPlannerTests.cs` (005-AC-08, 09).
- [x] T008 [005-US-01] Implement `src/backend/Domains/Mail/Dns/DnsRecord.cs`, `DomainMailCapabilities.cs`, `MailPlatformHosts.cs`, `DesiredDnsRecords.cs`, `DnsRecordStatus.cs`.
- [x] T009 [005-US-03] Implement `src/backend/Domains/Mail/Dns/SpfRecord.cs` and `DnsPlanner.cs`.

## Phase 2 — Guided domain setup and verification (MVP)

- [x] T011 [P] [005-US-01] Add failing tenant-scoped records/verify and budget tests in `tests/backend/Applications.Tests/DnsRecordsHttpTests.cs` (005-AC-02, 17, 18).
- [x] T013 [005-US-01] Add `src/backend/Business/Mail/Dns/IDomainMailCapabilities.cs` and `DnsRecordsService.cs`; add GET records and POST verify in `src/backend/Applications/Email/DnsProvisioningEndpoints.cs`, map them from `Administration/AdminEndpoints.cs`, bind `MailPlatform:*` in `Email/DnsProvisioningConfiguration.cs`, register in `Program.cs`.
- [x] T014 [005-US-01] Admit the routes in `deploy/nginx/admin-nginx.conf` and pass `tools/containers/test_admin_route_contract.py`.
- [x] T015 [005-US-01] Add failing Playwright tests in `src/frontend/tests/dns.spec.ts` for copy, per-record errors, re-check and throttling (005-AC-17, 18).
- [x] T016 [005-US-01] Implement `src/frontend/DnsRecordsPanel.tsx` and records calls in `api.ts`, `i18n.ts`.
- [x] T017 [005-US-01] Add failing `src/frontend/tests/domain-setup.spec.ts` for the steps, resume, ready-to-send summary, narrow screen and Italian (005-AC-16).
- [x] T018 [005-US-01] Implement `src/frontend/DomainSetupPanel.tsx`, integrating `DomainPanel.tsx`, `DkimPanel.tsx` and a link to `SenderPanel.tsx` through `App.tsx`.
- [x] T019 [005-US-01] Write the tenant guide `docs/dns-records.md` and record evidence.

Phases 0–2 notes (2026-12-24, [evidence](../evidenze.md)): sending records cover only a relay with the sender as envelope address (002 phase 7 is not implemented), so 005-AC-21 is open; `SenderDnsRequirements` was added here instead of by 002 T031/T034. T018 leaves `DkimPanel.tsx` unchanged: replacing a key in use stays in the domain list, with its confirmation. The "ready to send" summary uses the delivery selection, because 002 reports no SPF, DMARC or return-path readiness yet (005-FR-035).

## Phase 3 — Provider port, contract suite and Azure DNS (MVP)

- [x] T020 [005-US-03] Add `src/backend/Business/Mail/Dns/IDnsZoneProvider.cs`, `IDnsZoneResolver.cs` and the failing contract suite `tests/backend/Applications.Tests/DnsZoneProviderContractTests.cs` with fake `InMemoryDnsZoneProvider.cs`.
- [x] T021 [005-US-03] Add failing bounded-scope tests in `tests/backend/Applications.Tests/BoundedDnsZoneProviderTests.cs` (005-AC-15), then `src/backend/Infrastructures/Dns/BoundedDnsZoneProvider.cs`.
- [x] T022 [005-US-03] Add fixtures in `tests/backend/Applications.Tests/Fixtures/Dns/AzureDns/` and failing `AzureDnsZoneProviderTests.cs` (etag conflicts, apex, TXT segments, managed identity and service principal, strict resource ID).
- [x] T023 [005-US-03] Implement `src/backend/Infrastructures/Dns/AzureDns/AzureDnsZoneProvider.cs` and `AzureDnsCredentialFactory.cs` with fixed endpoints and bounded transport.

## Phase 4 — Connections, consent and custody (MVP)

- [x] T024 [P] [005-US-02] Add failing envelope tests (wrong tenant/zone/key, tamper, redaction) in `tests/backend/Applications.Tests/DnsCredentialProtectorTests.cs`.
- [x] T025 [005-US-02] Add failing RLS, grant and revocation-erasure tests in `tests/backend/Applications.Tests/DnsConnectionPersistenceTests.cs` (005-AC-05–07).
- [x] T026 [005-US-02] Implement `src/backend/Infrastructures/Dns/DnsCredentialProtector.cs`, `src/backend/Business/Mail/Dns/DnsConnectionService.cs`, `IDnsConnectionStore.cs`.
- [x] T027 [005-US-02] Add `AdministrationMigration<next>.cs` for connections, consents, domain settings, audit and budget; implement `src/backend/Infrastructures/Dns/PostgresDnsConnectionStore.cs`; migration duties.
- [x] T028 [005-US-02] Add failing HTTP tests in `tests/backend/Applications.Tests/DnsConnectionHttpTests.cs`, then endpoints, configuration (`EmailDns:Provisioning:*`, disabled by default), `VersionedKeyVaultSecrets.cs` slot and `RuntimeProfiles.cs` rules.
- [x] T029 [005-US-02] Admit routes in `deploy/nginx/admin-nginx.conf`; add `src/frontend/DnsConnectionPanel.tsx` with consent and permission guidance, section in `PortalNavigation.tsx`/`App.tsx`, update `tests/navigation.spec.ts` and `tests/dns.spec.ts`.
- [x] T030 [005-US-02] Add failing zone-grant tests (other tenant, other zone, revoked grant, tenant administrator denied) in `tests/backend/Applications.Tests/DnsZoneGrantTests.cs` (005-AC-20), then `DnsZoneGrantService.cs`, its migration and store, platform endpoints, nginx rules and `src/frontend/DnsZoneGrantPanel.tsx`; migration duties.
- [x] T031 [005-US-02] Add failing Terraform tests `infra/azure/network/tests/dns-provisioning.tftest.hcl`, then `infra/azure/network/dns-provisioning.tf` (identity, zone-scoped role assignments, workload attachment, disabled by default) and `variables.tf`.

## Phase 5 — One-click preview and apply (MVP)

- [x] T032 [005-US-03] Add failing plan expiry, stale state, approval, idempotent apply, lease recovery and partial/uncertain tests in `tests/backend/Applications.Tests/DnsOperationTests.cs` (005-AC-08–11).
- [x] T033 [005-US-03] Implement `src/backend/Business/Mail/Dns/DnsPlanService.cs`, `DnsOperationService.cs`, `IDnsOperationStore.cs`, including name-server correspondence check.
- [x] T034 [005-US-03] Add `AdministrationMigration<next>.cs` (plans, operations, owned values with before/after, `rystem_dns_provision_*` functions) and `src/backend/Infrastructures/Dns/PostgresDnsOperationStore.cs`; migration duties including the new restricted role.
- [x] T035 [005-US-03] Implement `src/backend/Applications/Email/DnsProvisioningHostedService.cs` and the `DnsProvisioning` runtime profile with tests in `RuntimeProfilesTests.cs`.
- [x] T036 [005-US-03] Add plan/apply/operation endpoints, nginx rules and HTTP tests.
- [x] T037 [005-US-03] Add "Apply with provider", preview, approvals, progress, previous values and automatic re-check in `DnsRecordsPanel.tsx` with Playwright coverage (005-AC-19).
- [x] T038 [005-US-02] Document Azure DNS setup (managed identity assignment and least-privilege service principal, secret expiry) in `docs/dns-providers.md`.

Phases 3–5 and MVP gate notes (2026-12-24, [evidence](../evidenze.md)): the Azure adapter is tested only against a stand-in; T041–T043 are open. `IDnsZoneResolver.cs` (listed in T020) is not written: its only consumer is the challenge publisher (T052–T053). The Terraform variable of T031 is in `dns-provisioning.tf`. The controls of T037 are in `src/frontend/DnsApplyPanel.tsx`. The local stack has a simulated provider, compiled only into its own image.

## MVP gate

- [x] T039 Verify tenant isolation, denied access, secret and response redaction, budgets and disabled-by-default startup; record evidence.
- [x] T040 Update `docs/admin-api.md`, `docs/email-domains.md`, `docs/security.md`, deployment environment references and the ADR.

## External acceptance (MVP, real accounts and public zones)

- [ ] T041 Manual-mode acceptance on a public domain: a person follows only the portal to ready-to-send; record usability problems.
- [ ] T042 Azure DNS test zone: managed identity and, separately, zone-scoped service principal; grant denial, preview, apply, conflict, public verification; record sanitized evidence.
- [ ] T043 Send from the configured domain to independent mailboxes and record SPF, DKIM, DMARC and transport TLS results (needs the sending transport of feature 002 or an approved relay).

# Later

## Phase 6 — Remaining providers

- [x] T044 [P] [005-US-03] Cloudflare: fixtures, failing `CloudflareDnsZoneProviderTests.cs`, then `src/backend/Infrastructures/Dns/Cloudflare/CloudflareDnsZoneProvider.cs`.
- [x] T045 [P] [005-US-03] Route 53: fixtures, failing `Route53DnsZoneProviderTests.cs`, then `src/backend/Infrastructures/Dns/Route53/Route53DnsZoneProvider.cs`.
- [x] T046 [P] [005-US-03] Google Cloud DNS: fixtures, failing `GoogleCloudDnsZoneProviderTests.cs` (including ignored `token_uri`), then `src/backend/Infrastructures/Dns/GoogleCloudDns/GoogleCloudDnsZoneProvider.cs`.
- [x] T047 [005-US-02] Extend `docs/dns-providers.md`, `DnsConnectionPanel.tsx` and tests for the three providers.

## Phase 7 — Rollback and drift

- [x] T048 [005-US-04] Add failing rollback tests in `tests/backend/Domains.Tests/DnsPlannerTests.cs` and `DnsOperationTests.cs` (005-AC-12), then implement rollback plans, endpoint, nginx rule and UI.
- [x] T049 [005-US-04] Add failing drift transition, budget and no-repair tests in `tests/backend/Applications.Tests/DnsDriftTests.cs` (005-AC-13).
- [x] T050 [005-US-04] Add observations migration and functions, `src/backend/Business/Mail/Dns/DnsDriftService.cs`, scheduling in `DnsProvisioningHostedService.cs`; migration duties.
- [ ] T051 [005-US-04] Publish drift and operation events through the 003 mail event outbox (depends on 003; otherwise audit and admin state only). *Audit and admin state are done. The 003 outbox exists (schema 68) but its catalog is closed and every event belongs to a message, so DNS events need an amendment of specification 003 (event types and a domain scope) first.*

## Phase 8 — Challenges, operator zones and inbound records

- [ ] T052 [005-US-05] Add failing multi-value, cleanup-after-restart and authoritative-visibility tests in `tests/backend/Applications.Tests/DnsChallengePublisherTests.cs` (005-AC-14, 15).
- [ ] T053 [005-US-05] Implement `src/backend/Business/Mail/Dns/IDnsChallengePublisher.cs`, `DnsChallengePublisher.cs` and its persistence; migration duties.
- [ ] T054 [005-US-05] Add platform-only operator zone endpoints, nginx rules and "Platform DNS" panel with denial tests for tenant administrators.
- [ ] T055 [005-US-01] Add failing tests, then MX, SRV, autoconfig/autodiscover and TLS-RPT records in `DesiredDnsRecords.cs` and SRV/CAA lookups, gated by 004/009 capabilities.
- [ ] T056 [005-US-01] Add failing host-match and mode tests in `tests/backend/Applications.Tests/MtaStsHttpTests.cs`, then MTA-STS records, `src/backend/Applications/Email/MtaStsEndpoints.cs` and the exact-path rule in `deploy/nginx/nginx.conf`.

## External acceptance (later)

- [ ] T057 [P] Cloudflare test zone: least-privilege token, apply, conflict, rollback, drift.
- [ ] T058 [P] Route 53 test hosted zone: same checklist with zone-scoped IAM policy.
- [ ] T059 [P] Google Cloud DNS test zone: same checklist with zone-scoped service account.
- [ ] T060 Azure DNS rollback and drift; MTA-STS validation by an independent checker.
