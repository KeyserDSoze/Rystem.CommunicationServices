# Tasks: Portal security and onboarding

[Specification](spec.md) · [Plan](plan.md)

## Format

`[ ] T### [P?] [012-US-##] Description`

- All phases are **MVP**.
- Each phase starts with tests; observe the expected failure, implement, refactor. It ends with the solution (and Playwright where the portal changes) green, evidence in `specs/evidenze.md`, and can be committed on its own.
- "Migration duties" and the admin route rule are defined in the [plan](plan.md#project-structure). `<next>` is the next free migration number.

## Phase 0 — Baseline and decisions

- [x] T001 Record the current backend, tool and Playwright baseline in `specs/evidenze.md` (not a Red phase).
- [ ] T002 Confirm or change 012-PD-01–12 and OQ-019 in `specs/questioni-aperte.md`.

## Phase 1 — Security headers [012-US-03]

- [x] T003 [P] [012-US-03] Extend `tools/containers/run-admin-edge-smoke.sh` and `run-edge-smoke.sh` to require the headers of 012-FR-013 once each on documents, assets, API answers and errors (012-AC-13).
- [x] T004 [P] [012-US-03] Extend `tools/containers/test_deployment_probe.py`, then `verify-deployment.py`, with HSTS and CSP.
- [x] T005 [012-US-03] Add `src/frontend/tests/serve-dist.py` (headers read from `deploy/nginx/admin-nginx.conf`) and `tests/security-headers.spec.ts` (headers present, no violation, light and dark); use it in `playwright.config.ts` (012-AC-14).
- [x] T006 [012-US-03] Add the headers to `deploy/nginx/admin-nginx.conf`, `admin-proxy.conf`, `nginx.conf` and `email-proxy.conf`; keep `render_edges.py` tests green; update `docs/security.md` and `docs/container-deployment.md`.

## Phase 2 — Development proxy and real-backend portal test [012-US-08]

- [ ] T007 [P] [012-US-08] Add `src/frontend/scripts/test-dev-server.mjs` (routing, host rewrite, upgrade, loopback only), then `scripts/dev-server.mjs`, the `dev` script in `package.json` and instructions in `docs/frontend.md` (012-AC-31).
- [ ] T008 [P] [012-US-08] Add `tools/e2e/test_dns_stub.py`, then `tools/e2e/dns_stub.py`.
- [ ] T009 [012-US-08] Add `deploy/compose.e2e.yml` and `tools/e2e/run-portal-e2e.sh` with per-run certificates and secrets and loopback ports only.
- [ ] T010 [012-US-08] Add `src/frontend/playwright.e2e.config.ts` and `e2e/portal.spec.ts`: sign-in and password replacement as platform administrator, create organization, sign in to it, domain, verification through the stub, DKIM activation, sender, API key (012-AC-29 without MFA).
- [ ] T011 [012-US-08] Add the job to `.github/workflows/ci.yml`; record an observed run.

## Phase 3 — Sending does not stop [012-US-04]

- [x] T012 [P] [012-US-04] Add `tests/backend/Applications.Tests/OutboxCapacityTests.cs`: 10,000 finished rows accept, 10,000 unfinished refuse, other tenant unaffected, upgrade with data (012-AC-15, 012-AC-16).
- [x] T013 [012-US-04] Add `AdministrationMigration<next>.cs` (partial index, enqueue count); migration duties.
- [x] T014 [P] [012-US-04] Add `tests/backend/Applications.Tests/EmailWorkerDefaultsTests.cs`: default on, explicit off with warning, missing setting named, split profiles unchanged, DKIM refresh follows (012-AC-17).
- [x] T015 [012-US-04] Add `src/backend/Applications/Email/EmailWorkerDefaults.cs`; use it in `OutboxRetentionHostedService.cs` and `DnsRefreshHostedService.cs`; set explicit flags in existing public API tests.
- [x] T016 [012-US-04] Write the continuity ADR in `adr/`; update `docs/database-runtime.md`, `docs/email-domains.md`, `docs/public-email-api.md` and the `deploy/compose.yml` documentation, including the data erasure note for upgrades.

## Phase 4 — Actionable errors and identifiers [012-US-06]

- [x] T017 [012-US-06] Add `tests/backend/Applications.Tests/AdminErrorCodeTests.cs` (extract `PostgresHostFixture.cs` from `AdminHttpTests.cs` if not yet done): a stable `code` for every refusal of every admin route, no detail leaked (012-AC-24).
- [x] T018 [012-US-06] Add `src/backend/Applications/Administration/AdminError.cs`; use it in `AdminEndpoints.cs`, `MembershipEndpoints.cs`, `Organization*Endpoints.cs`, `Email/{Domain,Sender,ApiKey,RecipientSuppression}Endpoints.cs`.
- [x] T019 [P] [012-US-06] Add `src/frontend/tests/errors.spec.ts`: each code in EN/IT, 422 never "unavailable", unknown code fallback, message visible on a narrow screen (012-AC-23).
- [x] T020 [012-US-06] Add `src/frontend/errors.ts`; update `api.ts`, `App.tsx`, `i18n.ts`.
- [x] T021 [P] [012-US-06] Add `src/frontend/tests/identifiers.spec.ts`: full IDs, copy, clipboard unavailable, proof expiry (012-AC-25).
- [x] T022 [012-US-06] Add `CopyField.tsx`; use it in `SenderPanel.tsx`, `GroupPanel.tsx`, `KeyPanel.tsx` (IDs and the one-time secret), `DomainPanel.tsx`, `DkimPanel.tsx`, `OrganizationPanel.tsx` and the overview; return `verifiedUntil` through `api.ts`; update `docs/admin-api.md`.

## Phase 5 — Lockout-resistant sign-in [012-US-01]

- [x] T023 [P] [012-US-01] Add `tests/backend/Domains.Tests/LoginThrottlePolicyTests.cs`: bucket selection and address normalization.
- [x] T024 [012-US-01] Add `tests/backend/Applications.Tests/LoginThrottleHttpTests.cs`: known browser survives exhaustion, per-client isolation, account cap, unknown accounts, trusted proxy and spoofing, cookie flags, revocation on disable, persistence across hosts (012-AC-01–03).
- [x] T025 [012-US-01] Add `Domains/Administration/LoginThrottlePolicy.cs`; update `Business/Administration/AdminSessionService.cs`.
- [x] T026 [012-US-01] Add the migration (`admin_devices`, limits per bucket prefix); update `PostgresAdminSessionStore.cs`; migration duties.
- [x] T027 [012-US-01] Issue and read the cookie in `AdminEndpoints.cs`; add `Administration:TrustedProxyAddress`.
- [x] T028 [012-US-01] Change `run-admin-edge-smoke.sh` expectations (overwritten forwarding header), then `deploy/nginx/admin-proxy.conf`.
- [x] T029 [012-US-01] Write the sign-in ADR; update `docs/admin-api.md` and `docs/security.md`.

## Phase 6 — Password change, reset and recovery [012-US-02]

- [x] T030 [P] [012-US-02] Add `tests/backend/Applications.Tests/AdministratorResetHttpTests.cs`: reset effects, self, bootstrap, foreign tenant, stale actor, CSRF, audit (012-AC-09, 012-AC-10).
- [x] T031 [P] [012-US-02] Add `tests/backend/Applications.Tests/AdministratorRecoveryCommandTests.cs`: platform and tenant account, unthrottled, sessions gone, suspended tenant refused, extra arguments refused, runtime roles denied (012-AC-11, 012-AC-12).
- [x] T032 [012-US-02] Add `Business/Administration/AdministratorRecoveryService.cs`, the reset in `MembershipService.cs` and `PostgresMembershipStore.cs`, and the migration (audit actions, owner-only recovery function); migration duties.
- [x] T033 [012-US-02] Add the reset route in `MembershipEndpoints.cs` and `admin-nginx.conf`.
- [x] T034 [012-US-02] Add `Applications/Administration/AdministratorRecoveryCommand.cs` and its argument handling in `Program.cs`.
- [x] T035 [P] [012-US-02] Add `src/frontend/tests/account.spec.ts`: change password, reset a colleague, fields cleared, audit labels (012-AC-08).
- [x] T036 [012-US-02] Add `AccountPanel.tsx` (section for every role in `PortalNavigation.tsx`); add reset to `MembershipPanel.tsx`; labels in `AuditPanel.tsx`, `i18n.ts`, `api.ts`.
- [x] T037 [012-US-02] Write `docs/administrator-recovery.md` (Docker and Azure one-off job); update `docs/administrators.md`.

## Phase 7 — Second factor [012-US-01]

- [x] T038 [P] [012-US-01] Add `tests/backend/Domains.Tests/TotpTests.cs` (RFC 6238 vectors, drift, replay step) and `RecoveryCodesTests.cs`.
- [x] T039 [012-US-01] Add `tests/backend/Applications.Tests/MfaHttpTests.cs`: restricted session on every route group, enrolment, login with code and recovery code, concurrent replay, throttling, no disclosure before the password, unreadable secret fails closed, production refuses `RequireMfa=false` (012-AC-04–07).
- [x] T040 [012-US-01] Extend the recovery and reset tests for factor removal and the reset confirmation code.
- [x] T041 [012-US-01] Add `Domains/Administration/{Totp,RecoveryCodes}.cs` and `Business/Administration/{MfaService,IMfaStore,IMfaSecretProtector}.cs`.
- [x] T042 [012-US-01] Add the migration (`admin_mfa`, `admin_recovery_codes`, session enrolment flag, audit actions), `PostgresMfaStore.cs` and `DataProtectionMfaSecretProtector.cs`; migration duties.
- [x] T043 [012-US-01] Add `MfaEndpoints.cs`; extend `AdminEndpoints.cs` login, `AdminAuthentication.cs` claim and both policies; set `RequireMfa=false` explicitly in existing test hosts; add `admin-nginx.conf` routes.
- [x] T044 [012-US-01] Add `src/frontend/tests/mfa.spec.ts`: code step, enrolment with QR and text key, recovery codes once, nothing in storage, cleared when hidden, EN/IT.
- [x] T045 [012-US-01] Add `MfaPanels.tsx`; update `App.tsx`, `AccountPanel.tsx`, `api.ts`, `i18n.ts`, `package.json` (pinned QR library); re-run the header test.
- [ ] T046 [012-US-01] Enable MFA in the end-to-end test (computing codes in the test); update `docs/frontend.md`, `docs/admin-api.md` and the sign-in ADR. Documents and ADR 0258 done; the end-to-end test of Phase 2 does not exist yet.

## Phase 8 — Platform sections, readiness and first-run guide [012-US-05]

- [x] T047 [P] [012-US-05] Add `tests/backend/Applications.Tests/PlatformOwnOrganizationTests.cs`: domain, DKIM, sender, group, key and membership as platform administrator; foreign IDs denied (012-AC-19). A test that already passes is baseline, not Red.
- [x] T048 [012-US-05] Update `src/frontend/tests/navigation.spec.ts`, then `PortalNavigation.tsx` and `App.tsx` so the platform administrator has all tenant sections.
- [x] T049 [012-US-05] Add `tests/backend/Applications.Tests/SendReadinessTests.cs`: each check and state in the plan table, isolation, role grants (012-AC-21).
- [x] T050 [012-US-05] Add `Business/Email/{SendReadinessService,ISendReadinessStore}.cs`, `PostgresSendReadinessStore.cs` and the migration with the function; migration duties.
- [x] T051 [012-US-05] Add `Applications/Email/ReadinessEndpoints.cs`, `Portal:PublicApiBaseUrl` and the `admin-nginx.conf` route.
- [x] T052 [012-US-05] Add `src/frontend/tests/onboarding.spec.ts`: step states, resume, links, three readiness states, example request, narrow screen, IT (012-AC-20, 012-AC-22).
- [x] T053 [012-US-05] Add `GettingStartedPanel.tsx` on the overview; link 005 and 002 panels where present; replace the stale `foundation` text key.
- [ ] T054 [012-US-05] Write `docs/getting-started.md`; extend the end-to-end test to reach `ready` without leaving the platform session. Guide written; the end-to-end test of Phase 2 does not exist yet.
- [ ] T055 [012-US-05] When 002 T025 and T034–T036 are delivered, add the `transport`, `sender_dns` and test-send step with tests.

## Phase 9 — Configurable public limits [012-US-07]

- [ ] T056 [P] [012-US-07] Extend `tests/backend/Applications.Tests/ApiKeyIngressTests.cs`: separate lanes, configured limits, bounds, shared across hosts, global budget, role guard (012-AC-26–28).
- [ ] T057 [P] [012-US-07] Extend `tools/containers/test_render_edges.py` for a configurable email edge rate.
- [ ] T058 [012-US-07] Add the migration (lane, limit parameters), update `PostgresApiKeyIngressStore.cs`, `PostgresApiKeyAuthenticationStore.cs`, `Business/Email/IApiKeyIngressStore.cs`; migration duties.
- [ ] T059 [012-US-07] Update `Applications/Email/ApiKeyIngress.cs`, `PublicEmailEndpoints.cs`, `PublicEmailApiConfiguration.cs`.
- [ ] T060 [012-US-07] Update `deploy/nginx/nginx.conf`, `email-proxy.conf`, `render_edges.py`, the OpenAPI description if present, `docs/public-email-api.md`; write the limits ADR.

## Phase 10 — Browser to mail capture [012-US-08]

Needs 007 T006–T007.

- [ ] T061 [012-US-08] Add `src/frontend/e2e/send.spec.ts`: submit with the key issued in the browser, poll status, read the capture, verify DKIM against the stub record; observe it fail without mail services (012-AC-30).
- [ ] T062 [012-US-08] Add provisioning, public API, dispatch, retention, DNS refresh and Mailpit with STARTTLS to `deploy/compose.e2e.yml` and `run-portal-e2e.sh`.
- [ ] T063 [012-US-08] Run the full test in CI from a clean environment and record it (012-SC-006).

## Cross-cutting verification

- [ ] T064 Verify tenant isolation, denied access and absence of secrets, codes and tokens in responses, logs, audit and browser storage (012-SC-007).
- [ ] T065 Update `docs/functional-analysis.md`, `docs/security.md` and `specs/README.md` with the delivered state.

## External acceptance (real environment; keep open until evidence is recorded)

- [ ] T066 On the Azure deployment (007): headers at the portal, trusted proxy gives distinct client addresses, MFA with two common authenticator apps, offline recovery drill (012-AC-03, 012-AC-11).
- [ ] T067 Leave a deployment with published records running for 72 hours and send (012-SC-004).
- [ ] T068 Moderated first-run by a person who did not build it; record problems (012-SC-005).
