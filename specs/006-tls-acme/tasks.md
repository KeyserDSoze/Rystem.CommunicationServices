# Tasks: TLS certificates and ACME lifecycle

[Specification](spec.md) · [Plan](plan.md)

## Format

`[ ] T### [P?] [006-US-##] Description`

- Each phase ends green and can be committed on its own. Within a phase, add compiling stubs, then the tests, observe the expected failure, then implement.
- `<next>` is the next free migration number at implementation time.
- "Migration duties": update `PostgresAdministratorStore.cs` (`SchemaVersion`), `TenantDatabase.cs`, `RuntimeDatabaseGuard.cs`, `RestoredDatabaseVerification.cs`, `docs/database-runtime.md` and affected tests.
- Phases 0–3 are the **MVP** (0–2 for relay, 3 for direct delivery); phases 4–10 are **Later**.
- Phases 9 and 10 need the challenge publisher and MTA-STS work of [005](../005-dns-provisioning/tasks.md) (T052–T053, T056).

# MVP

## Phase 0 — Baseline and decisions (MVP)

- [ ] T001 Record the current test baseline in `specs/evidenze.md` (not a Red phase).
- [ ] T002 Confirm or change the OQ-011 proposed defaults in `specs/questioni-aperte.md`.

## Phase 1 — Azure web certificates (MVP, relay)

- [ ] T003 [006-US-01] Write the Azure MVP TLS ADR in `adr/` (next free number): platform and managed certificates, IP restriction limit, internal backend certificate.
- [ ] T004 [006-US-01] Add failing tests in `infra/azure/install/tests/install.tftest.hcl` and `tools/azure` (custom name records and binding, backend certificate creation and renewal), then implement them with 007.

## Phase 2 — Served certificate visibility (MVP)

- [ ] T005 [006-US-01] Add failing expiry level tests in `tests/backend/Domains.Tests/CertificateExpiryTests.cs`, then `src/backend/Domains/Mail/Certificates/CertificateExpiry.cs`.
- [ ] T006 [006-US-01] Add failing loopback probe tests (near expiry, wrong name, untrusted, timeout) in `tests/backend/Applications.Tests/CertificateMonitorTests.cs` (006-AC-03).
- [ ] T007 [006-US-01] Implement `src/backend/Business/Mail/Certificates/CertificateMonitorService.cs`, `src/backend/Infrastructures/Certificates/TlsCertificateProbe.cs`, `src/backend/Applications/Email/CertificateConfiguration.cs` and `CertificateMonitorHostedService.cs`.
- [ ] T008 [006-US-01] Add failing platform and tenant-denial tests in `tests/backend/Applications.Tests/CertificateHttpTests.cs`, then GET in `src/backend/Applications/Email/CertificateEndpoints.cs`; admit the route in `deploy/nginx/admin-nginx.conf`.
- [ ] T009 [006-US-01] Add failing `src/frontend/tests/certificates.spec.ts`, then `CertificatePanel.tsx`, `PortalNavigation.tsx`, `App.tsx`, `api.ts`, `i18n.ts`; update `tests/navigation.spec.ts`.
- [ ] T010 [006-US-01] Add the aggregate expiry metric in `src/backend/Applications/Email/AggregateMetricsExporter.cs` with tests.
- [ ] T011 [006-US-01] Write `docs/tls-certificates.md` (managed certificate conditions, DNS and CAA records, internal certificate renewal); the installation steps are in `docs/azure-install.md`.

## Phase 3 — Certificate source for the bounce listener (MVP, direct delivery)

- [ ] T012 [006-US-02] Add `src/backend/Business/Mail/Certificates/ICertificateSource.cs` and a synthetic CA helper `tests/backend/Applications.Tests/SyntheticCertificates.cs`.
- [ ] T013 [P] [006-US-02] Add failing validation tests (key, SAN, EKU, CA flag, dates, chain, algorithms) in `tests/backend/Applications.Tests/CertificateValidatorTests.cs` (006-AC-06).
- [ ] T014 [P] [006-US-02] Add failing loopback SNI, default host, reload and last-good tests in `tests/backend/Applications.Tests/FileCertificateSourceTests.cs` (006-AC-04, 05).
- [ ] T015 [006-US-02] Implement `src/backend/Infrastructures/Certificates/CertificateValidator.cs`, `FileCertificateSource.cs`, `TlsServerOptions.cs`, `CertificateSourceRegistration.cs`.
- [ ] T016 [006-US-02] Add failing source configuration tests (disabled by default) in `tests/backend/Applications.Tests/CertificateConfigurationTests.cs`, then bind them in `src/backend/Infrastructures/Certificates/CertificateSourceRegistration.cs` for `MailHost`.
- [ ] T017 [006-US-02] Document file mode and reuse of existing staging tools in `docs/tls-certificates.md`.

## External acceptance (MVP, real Azure)

- [ ] T018 Check API and portal with an independent TLS client; confirm TLS 1.2+, trusted chain and matching portal expiry (006-AC-01, 03).
- [ ] T019 Bind a real custom API name and record the managed certificate, its issuer and renewal state (006-AC-02).
- [ ] T020 Verify STARTTLS on the bounce host from the Internet with and without SNI (after 004 and 007 deploy it).

# Later

## Phase 4 — Domain policy

- [ ] T021 Write the TLS lifecycle ADR in `adr/` (next free number): source contract, custody, in-house ACME, activation.
- [ ] T022 [P] [006-US-04] Add failing renewal-time and ACME alert-level tests for long and short lifetimes in `tests/backend/Domains.Tests/CertificateRenewalPolicyTests.cs`.
- [ ] T023 [P] [006-US-06] Add failing host name and tenant-ownership rules in `tests/backend/Domains.Tests/CertificateHostNameTests.cs`.
- [ ] T024 [006-US-04] Implement `src/backend/Domains/Mail/Certificates/CertificateRenewalPolicy.cs`, `CertificateHostName.cs`; extend `CertificateExpiry.cs`.

## Phase 5 — Shared custody and database source

- [ ] T025 [P] [006-US-04] Add failing envelope tests in `tests/backend/Applications.Tests/CertificateKeyProtectorTests.cs`.
- [ ] T026 [006-US-04] Add failing RLS, per-usage reader, activation, notify/poll and node status tests in `tests/backend/Applications.Tests/CertificatePersistenceTests.cs`.
- [ ] T027 [006-US-04] Implement `src/backend/Infrastructures/Certificates/CertificateKeyProtector.cs` and `src/backend/Business/Mail/Certificates/ICertificateStore.cs`, `CertificateActivationService.cs`.
- [ ] T028 [006-US-04] Add `AdministrationMigration<next>.cs` (hosts, generations, node status, audit, reader functions), `PostgresCertificateStore.cs`, `PostgresCertificateSource.cs`; migration duties and two restricted roles.
- [ ] T029 [006-US-04] Add slot `CertificateWrappingKey` in `VersionedKeyVaultSecrets.cs` with tests.

## Phase 6 — ACME protocol client

- [ ] T030 [P] [006-US-03] Add failing JWS, thumbprint, key authorization, DNS digest, EAB, CSR and ARI certificate ID vectors in `tests/backend/Applications.Tests/AcmeJwsTests.cs`.
- [ ] T031 [006-US-03] Add a fake server `tests/backend/Applications.Tests/FakeAcmeHandler.cs` and failing flow and error tests in `AcmeClientTests.cs` (006-AC-08).
- [ ] T032 [006-US-03] Implement `src/backend/Infrastructures/Certificates/Acme/JwsSigner.cs`, `AcmeCsr.cs`, `AriCertificateId.cs`.
- [ ] T033 [006-US-03] Implement `src/backend/Infrastructures/Certificates/Acme/AcmeClient.cs` and `src/backend/Business/Mail/Certificates/IAcmeClient.cs`.

## Phase 7 — Issuance with HTTP-01

- [ ] T034 [006-US-03] Add failing lease, fencing, resume-after-finalize and two-worker tests in `tests/backend/Applications.Tests/AcmeOrderPersistenceTests.cs` (006-AC-07, 09).
- [ ] T035 [006-US-03] Add `AdministrationMigration<next>.cs` (accounts, orders, HTTP challenges, lifecycle functions) and `PostgresAcmeOrderStore.cs`; migration duties.
- [ ] T036 [006-US-03] Implement `src/backend/Business/Mail/Certificates/CertificateIssuanceService.cs` and `src/backend/Applications/Email/CertificateLifecycleHostedService.cs`.
- [ ] T037 [006-US-03] Add `CertificateLifecycle` to `RuntimeProfiles.cs` with tests in `RuntimeProfilesTests.cs`.
- [ ] T038 [006-US-03] Add failing host/token tests in `tests/backend/Applications.Tests/AcmeChallengeHttpTests.cs`, then `src/backend/Applications/Email/AcmeChallengeEndpoints.cs`.
- [ ] T039 [006-US-03] Add the challenge-only port 80 server to `deploy/nginx/nginx.conf` and extend `tools/containers/test_admin_route_contract.py` (admin ingress stays unchanged) and `tools/containers/run-edge-smoke.sh`.
- [ ] T040 [006-US-03] Add `tools/acme/compose.pebble.yml` (pinned digests), `tools/acme/run-pebble-lab.sh`, `tests/backend/Applications.Tests/PebbleAcceptanceTests.cs` and a CI job in `.github/workflows/ci.yml`; the lab fails if the tests did not run.

## Phase 8 — Renewal, rollback and alerting

- [ ] T041 [006-US-04] Add failing controlled-clock tests for ARI window, fallback, backoff, hold and alerts in `tests/backend/Applications.Tests/CertificateLifecycleTests.cs` (006-AC-10–12).
- [ ] T042 [006-US-04] Implement `src/backend/Business/Mail/Certificates/CertificateRenewalService.cs` including revocation and old-key erasure.
- [ ] T043 [006-US-04] Extend platform endpoints with actions in `src/backend/Applications/Email/CertificateEndpoints.cs` with tenant-denial tests in `CertificateHttpTests.cs`; admit routes in `deploy/nginx/admin-nginx.conf`.
- [ ] T044 [006-US-04] Extend `src/frontend/tests/certificates.spec.ts`, then `CertificatePanel.tsx`, `api.ts`, `i18n.ts` with state and actions.
- [ ] T045 [006-US-04] Add aggregate certificate metrics in `src/backend/Applications/Email/WorkerTelemetry.cs` / `AggregateMetricsExporter.cs` and 003 events when available.

## Phase 9 — DNS-01 and delegation

- [ ] T046 [006-US-05] Add failing publish/visibility/cleanup, delegation, challenge-choice and CAA tests in `tests/backend/Applications.Tests/AcmeDnsChallengeTests.cs` with a fake publisher (006-AC-13).
- [ ] T047 [006-US-05] Implement `src/backend/Business/Mail/Certificates/Dns01Challenge.cs`, `CertificatePreflight.cs`; add delegation persistence; migration duties.
- [ ] T048 [006-US-05] Extend `tools/acme/run-pebble-lab.sh` and `PebbleAcceptanceTests.cs` with pebble-challtestsrv DNS-01 and delegation.

## Phase 10 — Tenant hosts and web edge export

- [ ] T049 [006-US-06] Add failing ownership, uniqueness, limit, release and suspension tests in `tests/backend/Applications.Tests/CertificateHostnameTests.cs` (006-AC-14, 15).
- [ ] T050 [006-US-06] Implement `src/backend/Business/Mail/Certificates/CertificateHostInventory.cs` using 005 domain settings and capabilities.
- [ ] T051 [006-US-06] Add tenant host endpoints, nginx rules and HTTP isolation tests.
- [ ] T052 [006-US-06] Add `src/frontend/HostnamePanel.tsx` inside `DomainPanel.tsx` with Playwright coverage.
- [ ] T053 [006-US-06] Add failing atomic-export tests in `tests/backend/Applications.Tests/CertificateFileExporterTests.cs`, then `src/backend/Infrastructures/Certificates/CertificateFileExporter.cs`.
- [ ] T054 [006-US-06] Add `tools/containers/tls_reload_watch.sh`, SNI map includes in `deploy/nginx/nginx.conf`, shared volume in `deploy/compose.yml`, and tests in `tools/containers/test_tls_reload_watch.py`.

## Cross-cutting verification

- [ ] T055 Verify tenant isolation, per-usage key access, log redaction, DB-outage behavior and disabled-by-default startup; record evidence.
- [ ] T056 Update `docs/tls-certificates.md`, `docs/admin-tls-renewal.md`, `docs/backup-recovery.md`, `docs/security.md`, `docs/admin-api.md` and the ADR.

## External acceptance (later, real infrastructure)

- [ ] T057 Public CA staging: HTTP-01 for the web host and MTA-STS host from the Internet on port 80.
- [ ] T058 Public CA staging: DNS-01 for mail hosts with at least one real provider from 005, plus delegation.
- [ ] T059 Public CA production issuance and one real ARI-driven renewal with two replicas.
- [ ] T060 After 004/009 listeners exist: verify STARTTLS and implicit TLS with independent clients and an external TLS checker, with and without SNI.
- [ ] T061 Kubernetes file mode with cert-manager secret rotation without pod restart.
