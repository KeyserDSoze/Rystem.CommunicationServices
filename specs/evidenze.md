# Verification evidence and residual checks

Record only checks that actually ran. A task may be marked complete only when its evidence identifies revision, environment, command or procedure, date and result. Keep sensitive operational evidence in approved systems rather than this repository.

## Baseline recorded 2026-12-23

| Item | Value |
|---|---|
| Repository revision | `bbf1099` (`main` at inspection; working tree also contains the untracked functional-analysis draft). |
| Environment | Linux development workspace; temporary .NET SDK 11.0.101 under `/tmp/opencode/dotnet11`; ephemeral PostgreSQL 17 Alpine container using tmpfs on `127.0.0.1:5432`. |
| Inspection | Read current architecture, public API, submission, DNS/DKIM, TLS, deployment and acceptance documentation; inspected current domain submission, API parser and MIME composer. |
| Result | At baseline, public submission was plain-text only and the outbound worker composed bounded plain-text MIME. Current API/status and private DSN paths do not implement customer webhooks or general inbound mailboxes. |
| Tests | Baseline command `dotnet test Rystem.CommunicationServices.slnx -c Release --no-restore` — Domains.Tests: 115 passed; Applications.Tests: 422 passed, 2 skipped; total 537 passed, 2 skipped, 0 failed. PostgreSQL ran in an ephemeral tmpfs container, stopped after the run. This is the pre-runtime snapshot. |

## Coverage matrix

| Feature | Evidence present | Residual evidence required |
|---|---|---|
| 001 · Outbound HTML and attachments | Domain, public API, PostgreSQL outbox/worker, and independently parsed MIME tests cover HTML-only and combined content; exact HTML idempotency replay/conflict; v1 text compatibility; HTML retention; and upgrade/restart behavior. Cc, Bcc, Reply-To and fingerprint v3 are covered through the hosted dispatcher and synthetic TLS relay (see 2026-12-24 entry). | Strict observed-red evidence remains incomplete for endpoint/MIME tests; attachment storage, scanning, lifecycle and actual hosted attachment transport acceptance remain blocked. |
| 002 · Tenant-selected delivery | Existing relay/Postfix labs and configuration tests. | Tenant-specific selection, direct-MX live acceptance, network/reputation/IP readiness and no-duplicate uncertainty behavior. |
| 003 · Delivery webhooks | Status and DSN tests; signature vector, destination safety, dispatcher, administration, portal and a local end-to-end journey with a lab receiver (2026-12-27). | A public receiver from the target environment, deployed egress rules and key custody (T034–T036). |
| 004 · Inbound mailboxes | No general inbound mailbox implementation. | SMTP edge, anti-abuse, persistence/recovery, IMAP/API and both authentication paths in an isolated live deployment. |
| 005 · Tenant DNS provisioning | Existing DNS ownership and diagnostic tests. | Provider-specific credential isolation, mutation/rollback tests and real provider acceptance. |
| 006 · TLS/ACME lifecycle | Existing TLS validation and certificate staging helper tests/docs. | Automated ACME issuance/renewal, activation, monitoring and rollback for edge and MTA. |
| 007 · Deployment expansion | Existing Docker packaging and Azure evidence/docs. | Kubernetes, AWS and Google Cloud validation and real environment acceptance per phase. |

No product or deployment capability is declared production-ready by this baseline.

## HTML runtime slice verified 2026-12-23

| Item | Value |
|---|---|
| Revision | Uncommitted working tree on `main`, based on `bbf1099`; runtime changes are limited to the HTML slice. |
| Environment | Linux development workspace; temporary .NET SDK 11.0.101 at `/tmp/opencode/dotnet11`; ephemeral PostgreSQL 17 Alpine on tmpfs at `127.0.0.1:5432`, stopped after testing. |
| Full test command | `dotnet test Rystem.CommunicationServices.slnx -c Release --no-restore` |
| Result | Domains.Tests: 116 passed; Applications.Tests: 423 passed, 2 skipped; total 539 passed, 2 skipped, 0 failed. |
| Coverage | HTML-only/combined domain validation and v2 fingerprint, API acceptance and replay/conflict, MIME alternatives, worker persistence/restart, retention compatibility, restricted database roles and schema 38 upgrade. |
| Red-phase evidence | The new domain test first failed to compile because the HTML overload/property did not exist. The initial endpoint/MIME test run stopped at nullable compiler errors before executing those assertions; `specs/001-outbound-content/tasks.md` leaves those strict Red-phase tasks open. |
| Migration fix | An initial full run found schema 38 was not repeatable during a simulated upgrade repair (`html_body` already existed). The migration was made idempotent; the focused upgrade test and final full suite then passed. |
| Remaining gates | Attachment policy/provider decisions OQ-001–004 and OQ-014, attachment storage/scan tests and operational acceptance are unresolved. Green local tests do not establish production readiness. |

## HTML relay dispatch fix verified 2026-12-24

| Item | Value |
|---|---|
| Defect | The HTML increment (`2ecc2bb`) composed HTML messages, but the relay adapter accepted only `text/plain`, so they ended as `uncertain` without reaching the relay. The earlier local results did not cover dispatch. |
| Revision | `c3c3442` on `main`; CI triggered by tag `test-20261224-html-dispatch`. |
| Red phase | `MailKitEmailTransportTests.Composed_content_variants_reach_the_relay` failed for HTML-only and combined content and passed for plain text before the fix. |
| Local result | Domains.Tests: 116 passed; Applications.Tests: 429 passed, 2 skipped, 0 failed. SMTP TLS laboratory: 6 cases, including `smtp-html` and `smtp-alternative`, with independent DKIM verification of the received bytes. |
| CI result | `CI` workflow (run 51540846293, includes TLS, Postfix and Mailpit laboratories) and `Frontend CI` passed. `Azure Terraform validation` failed for defects that predate this change. |
| Not tested | Delivery to a real relay or mailbox provider. |

## Cc, Bcc, Reply-To and fingerprint v3 verified 2026-12-24

| Item | Value |
|---|---|
| Scope | Specification 001 Phase 4 (T027–T033), ADR 0253, schema 39, issue #282. |
| Revision | Uncommitted working tree on `main`, based on `fd9c3e5`. |
| Environment | Linux development workspace; .NET SDK 11.0.101; ephemeral PostgreSQL 17 Alpine on tmpfs at `127.0.0.1:5432`, stopped after testing. |
| Full test command | `dotnet test Rystem.CommunicationServices.slnx -c Release` |
| Full result | Domains.Tests: 121 passed; Applications.Tests: 443 passed, 2 skipped; total 564 passed, 2 skipped, 0 failed. Environment-gated lab tests return early in this run. |
| SMTP TLS laboratory | `SmtpTlsAcceptanceTests` and `AdminHttpTests.Hosted_address_roles_*`, 8 passed, with a temporary self-signed certificate added to a private CA bundle through `SSL_CERT_FILE` (system trust store not changed). `tools/dkim/verify-fixtures.py --smtp` (dkimpy) verified all 7 captures, including `smtp-roles` (composed message, DSN) and `smtp-hosted-roles` (public API, PostgreSQL, hosted dispatcher): every recipient received `RCPT TO`, `Cc` and `Reply-To` present, no `Bcc` header or Bcc address. The non-SMTP fixtures also verified. |

Red runs, each with signature-only stubs or the unchanged component, followed by green:

| Behaviour | Observed failure |
|---|---|
| Role lists, bounds, cross-list duplicates, v3 vectors (computed independently in Python) | 3 `EmailSubmissionTests` assertion failures. The v1/v2 pinned vectors and empty-list equivalence passed before the change as compatibility guards. |
| Cc/Reply-To headers, no Bcc, DKIM coverage, envelope role comparison | 3 failures in `MimeKitEmailComposerTests` and `DkimMimeSignerTests`. |
| Relay adapter accepts the composed message | With the new composer and the old validator, 5 `MailKitEmailTransportTests` cases ended before connecting; `smtp-roles` failed in the TLS laboratory against the previous adapter. |
| Altered address headers refused | Passed against the old validator (it refused every Cc); removing the new bare-mailbox rule made it fail, then restored. |
| Recipient on an internationalized domain (also To only, an existing defect) | 2 cases refused before connection until the comparison used the encoded address. |
| Public API parsing, replay, suppression, delivery, bounce, purge; upgrade from a schema built by migrations 1–38 | 400 instead of 409/202 before parsing; then 403 instead of 409/202 with a schema 39 stub whose enqueue denied everything. |
| Upgrade repair replaying migrations 38 and 39 over v3 rows | `23514` check violation in migration 038, then green. |

Not run: Postfix and Mailpit laboratories (they change the system trust store), CI, any real relay or mailbox provider. The Postfix hosted test was only updated for the new grant signature. Phase 4 local evidence does not establish production readiness.

## Internationalized sender fix, sender display name and OpenAPI description verified 2026-12-24

| Item | Value |
|---|---|
| Scope | Specification 001 T098, Phase 5 (T034–T040) and Phase 6 (T041–T043), ADR 0253, schema 40, issue #282. |
| Revision | Uncommitted working tree on `main`, based on `7981e6b`. |
| Environment | Linux development workspace; .NET SDK 11.0.101; Node 22.23.5; ephemeral PostgreSQL 17 Alpine on tmpfs at `127.0.0.1:5432`, stopped after testing. |
| Full test command | `dotnet test Rystem.CommunicationServices.slnx -c Release`, with `SSL_CERT_FILE` and `SMTP_TLS_PFX` pointing to a temporary private CA bundle and certificate (system trust store not changed). |
| Full result | Domains.Tests: 157 passed; Applications.Tests: 482 passed, 2 skipped; total 639 passed, 2 skipped, 0 failed. |
| DKIM | `tools/dkim/verify-fixtures.py`, with and without `--smtp` (dkimpy), verified 14 fixtures, including the captures `smtp-idn`, `smtp-name` and `smtp-name-unicode` and sender name tamper controls. |
| Frontend | In `src/frontend`: `npm run typecheck` and `npm run build` succeeded; `npm test` 16 passed (synthetic HTTP responses). |
| Edge and tooling | `run-edge-smoke.sh` and `run-admin-edge-smoke.sh` passed with real NGINX; `python3 -m unittest discover -s tools/containers` 60 tests, 10 skipped (non-root fixtures); `tools/openapi/validate.sh` accepted the description, and the validator rejected a copy with one required field removed. |

Red runs, followed by green:

| Behaviour | Observed failure |
|---|---|
| Sender on an `xn--` domain | 2 `MailKitEmailTransportTests` theory cases failed; `smtp-idn` failed in the TLS laboratory with the fix stashed. |
| Display name domain rule | With a stub, 31 `SenderDisplayNameTests` failed and 5 passed. |
| Persistence, admin API, composition, relay check, DKIM, dispatch, upgrade and grants | With signature-only stubs, 35 failed and 83 passed; 162 passed after implementation. |
| Portal | `tests/senders.spec.ts` failed on the missing field. |
| Admin edge | `test_admin_route_contract` failed because NGINX did not admit the new `display-name` route. |
| OpenAPI description | The 4 `OpenApiContractTests` failed with 404. After green, three deliberate changes to the document (a limit, a status code, a request member) each failed a test. |

Not run: CI (including the new validator step), Postfix and Mailpit laboratories (they change the system trust store), any real relay or mailbox provider. `tools/containers/check-compose.sh` fails on this host with `KeyError: 'create_host_path'` in the local Docker Compose output; neither the script nor the Compose files changed. The `npm install` lockfile was not kept. This local evidence does not establish delivery, header rendering at a mailbox provider or production readiness.

CI for `7981e6b` (Cc, Bcc, Reply-To) on tag `test-20261224-recipients`: `CI` 51546910077, `Frontend CI` 51546910032 and `Azure Terraform validation` 51546909958 passed.

## Portal security, sending continuity and actionable errors verified 2026-12-24

| Item | Value |
|---|---|
| Scope | Specification 012 T001, Phase 1 (T003–T006), Phase 3 (T012–T016) and Phase 4 (T017–T022), ADR 0254, schema 41, issue #283. |
| Revision | Uncommitted working tree on `main`, based on `26f6b4b`. |
| Environment | Linux development workspace; .NET SDK 11.0.101; Node 22.23.5; ephemeral PostgreSQL 17 Alpine on tmpfs at `127.0.0.1:5432`, stopped after testing; Docker NGINX for the edge smokes. |
| Baseline (T001) | At `26f6b4b` before changes: Domains.Tests 157 passed; Applications.Tests 482 passed, 2 skipped; `python3 -m unittest discover -s tools/containers` 60 tests OK, 10 skipped; `npm run typecheck` and `npm run build` succeeded, `npm test` 16 passed; both edge smokes passed; `check-compose.sh` already failed with `KeyError: 'create_host_path'`. |
| Full backend | `dotnet test Rystem.CommunicationServices.slnx -c Release` — Domains.Tests 157 passed; Applications.Tests 504 passed, 2 skipped; total 661 passed, 2 skipped, 0 failed. |
| Frontend | In `src/frontend`: `npm run typecheck` and `npm run build` succeeded; `npm test` 52 passed (synthetic HTTP responses, served with the admin edge headers). |
| Edge and tooling | `run-smoke.sh`, `run-edge-smoke.sh` and `run-admin-edge-smoke.sh` passed; `python3 -m unittest discover -s tools/containers` 62 tests OK, 10 skipped. |

Red runs, followed by green:

| Behaviour | Observed failure |
|---|---|
| Admin edge headers (T003, T006) | `run-admin-edge-smoke.sh` failed on missing HSTS, CSP, Permissions-Policy, COOP and CORP. |
| Public edge headers (T003, T006) | `run-edge-smoke.sh` failed on missing HSTS and `nosniff`. |
| Deployment probe (T004) | 13 assertions in `test_deployment_probe.py` failed. |
| Built portal under the policy (T005) | `tests/security-headers.spec.ts`: 2 failed (no HSTS; an injected inline script ran), 4 passed. |
| Outbox capacity (T012) | 3 `OutboxCapacityTests` failed (`Expected: 1, Actual: 5`). |
| Worker defaults (T014) | 7 `EmailWorkerDefaultsTests` failed, 9 passed (unchanged behaviour). |
| Refusal codes (T017) | 3 of 3 `AdminErrorCodeTests` failed on refusals without a body. |
| Portal messages (T019) | `tests/errors.spec.ts`: 19 failed, 5 passed (messages already correct), against the portal build made before the change. An earlier run that looked for a wrong button name is not counted. |
| Identifiers (T021) | `tests/identifiers.spec.ts`: 6 of 6 failed, against the portal build made before the change. |

Not run: CI, Postfix and Mailpit laboratories, any real relay, DNS provider, browser other than Chromium or production deployment. The `npm install` lockfile was not kept. 012-AC-18 is only partly met: an explicit opt-out is logged, but the overview and readiness display belong to Phase 8. The restore verification change for the new worker defaults has no dedicated test.

CI for `26f6b4b` (display name, OpenAPI, IDN DKIM) on tag `test-20261224-displayname`: `CI` 51554176134, `Frontend CI` 51554176153 and `Azure Terraform validation` 51554176064 passed.

## Send fence across DNS refresh, sign-in protection and password recovery verified 2026-12-24

| Item | Value |
|---|---|
| Scope | 002-FR-010 (ADR 0255, schema 42); specification 012 Phase 5 (T023–T029, ADR 0256, schema 43) and Phase 6 (T030–T037, ADR 0257, schema 44), issue #283. |
| Revision | Uncommitted working tree on `main`, based on `6a19d32`. |
| Environment | Linux development workspace; .NET SDK 11.0.101; Node 22.23.5; ephemeral PostgreSQL 17 Alpine on tmpfs at `127.0.0.1:5432`, stopped after testing; Docker NGINX for the edge smokes. |
| Full backend | `dotnet test Rystem.CommunicationServices.slnx -c Release` — Domains.Tests 169 passed; Applications.Tests 552 passed, 2 skipped; total 721 passed, 2 skipped, 0 failed (two consecutive runs on a new database). |
| Frontend | In `src/frontend`: `npm run typecheck` and `npm run build` succeeded; `npm test` 56 passed (synthetic HTTP responses, served with the admin edge headers). |
| Edge and tooling | `run-smoke.sh`, `run-edge-smoke.sh` and `run-admin-edge-smoke.sh` passed; `python3 -m unittest discover -s tools/containers` 62 tests OK, 10 skipped. |

Red runs, followed by green:

| Behaviour | Observed failure |
|---|---|
| Queued message across a proof refresh (002-FR-010) | `DnsRefreshSendFenceTests`: 8 failed, 16 passed (the passing cases are the denials that must stay); 24 of 24 passed after the change. |
| Throttle buckets (T023) | 9 `LoginThrottlePolicyTests` failed, 3 passed. |
| Sign-in protection (T024) | 13 of 13 `LoginThrottleHttpTests` failed. |
| Admin edge forwarded address (T028) | `run-admin-edge-smoke.sh` failed on `forwarded client address`. |
| Password reset and offline recovery (T030, T031) | 11 of 11 `AdministratorResetHttpTests` and `AdministratorRecoveryCommandTests` failed. |
| Reset route at the edge (T033) | The admin route contract test and `run-admin-edge-smoke.sh` failed until `admin-nginx.conf` admitted the route. |
| Recovery function grant | With the role guard clause removed, the production restricted-role test failed; restored, it passed. |
| Portal account page (T035) | `tests/account.spec.ts`: 4 of 4 failed. |

One full run failed `Refresh_between_signing_and_handoff_does_not_deny` (`RetryRecorded` instead of `AcceptedRecorded`). DKIM signing has one slot per process and test classes sign in parallel; holding the slot on purpose gave the same failure. The three classes that sign now share an xUnit collection.

Limits of this evidence: no 002 task is marked, because none is fully covered (recipient units and attempts are still open). The second factor (012 Phase 7) is not implemented, so 012-AC-09 and 012-AC-11 are met only for password, sessions and known browsers, and a reset needs no confirmation code yet. Not run: CI, Postfix and Mailpit laboratories, the Azure recovery job (packaging belongs to 007), any real relay, DNS provider or production deployment. `tools/containers/check-compose.sh` still fails on this host with `KeyError: 'create_host_path'`.

CI for `6a19d32` (portal hardening) on tag `test-20261224-portal`: `CI` 51566624158, `Frontend CI` 51566624258 and `Azure Terraform validation` 51566624234 passed.

## Second factor, platform sections, send readiness and first-run guide verified 2026-12-24

| Item | Value |
|---|---|
| Scope | Specification 012 Phase 7 (T038–T045, ADR 0258, schema 45) and Phase 8 (T047–T053, ADR 0259, schema 46, `docs/getting-started.md`), issue #283. |
| Revision | Uncommitted working tree on `main`, based on `77e205a`. |
| Environment | Linux development workspace; .NET SDK 11.0.101; Node 22.23.5; ephemeral PostgreSQL 17 Alpine on tmpfs at `127.0.0.1:5432`, stopped after testing; Docker NGINX for the edge smokes; Chromium. |
| Full backend | `dotnet test Rystem.CommunicationServices.slnx -c Release` — Domains.Tests 208 passed; Applications.Tests 579 passed, 2 skipped; total 787 passed, 2 skipped, 0 failed. |
| Frontend | In `src/frontend`: `npm run typecheck` and `npm run build` succeeded; `npm test` 73 passed (synthetic HTTP responses, served with the admin edge headers). |
| Edge and tooling | `run-smoke.sh`, `run-edge-smoke.sh` and `run-admin-edge-smoke.sh` passed; `python3 -m unittest discover -s tools/containers` 62 tests OK, 10 skipped. |

Red runs, followed by green:

| Behaviour | Observed failure |
|---|---|
| TOTP (RFC 6238 vectors) and recovery codes (T038) | 30 domain tests failed against stubs. |
| Second factor over HTTP, reset and recovery (T039, T040) | 13 new backend tests failed. |
| Second factor routes at the edge (T043) | 4 admin route contract failures until `admin-nginx.conf` admitted them. |
| Second factor in the portal (T044) | 7 failed (6 in `tests/mfa.spec.ts`, 1 updated reset test). |
| Platform administrator sections (T048) | The new `navigation.spec.ts` test failed on the missing section buttons. |
| Send readiness (T049) | 10 of 10 `SendReadinessTests` failed (no route, unusable public addresses accepted). |
| Example sender address | 5 `SendReadinessTests` failed on the missing `exampleFrom`. |
| First-run guide (T052) | 9 of 9 `tests/onboarding.spec.ts` failed. A later assertion that a waiting test message is not listed for action failed once before the fix. |

Not red first: `PlatformOwnOrganizationTests` (T047) passed at once, the API already allowed it (baseline). The CSP check of the second-factor views passed at once. The three cases for split profiles and the readiness edge route were added with their code; removing the profile condition, and then the NGINX entry, made the matching test fail.

Existing tests changed: the recovery function guard excludes exactly the route `auth/mfa/recovery-codes`; tenant role fixtures grant `rystem_readiness`; the platform navigation test expects the readiness request; the refusal message test answers it apart from the actions. The shared HTTP fixture now releases its connection pool on dispose: a full run peaked at 92 of PostgreSQL's 100 connections and once failed with `53300`, and peaked at 46 afterwards.

Limits of this evidence: T046 and T054 stay open because the end-to-end test of Phase 2 does not exist, and T055 waits for specification 002. So 012-AC-20 to 012-AC-22 are covered by backend tests and intercepted browser tests, not by a browser against the real backend. No authenticator app was used. Not run: CI, Postfix and Mailpit laboratories, any real relay, DNS provider, browser other than Chromium or production deployment. The `npm install` lockfile was not kept. `tools/containers/check-compose.sh` still fails on this host with `KeyError: 'create_host_path'`.

CI for `77e205a` (sign-in protection, password recovery) on tag `test-20261224-signin`: `CI` 51579026773, `Frontend CI` 51579026875 and `Azure Terraform validation` 51579026924 passed.

## 2026-12-24 — Local stack and browser-to-mail test against the real backend

| Item | Value |
|---|---|
| Scope | Specification 012 Phase 2 (T007–T010), T046, T054, Phase 10 (T061, T062), ADR 0260, issue #283. T011 and T063 stay open. |
| Revision | Uncommitted working tree on `main`, based on `a81afcd`. |
| Environment | Linux development workspace; .NET SDK 11.0.101; Node 22.23.5; Docker with Compose 2.40.3; ephemeral PostgreSQL 17 Alpine on tmpfs for the backend suite, stopped after testing; Chromium. |
| End to end | `tools/e2e/run-portal-e2e.sh` — 3 passed (16 s of browser time): sign-in with password replacement and TOTP, organization and its administrator, domain, DNS proof through the stub, DKIM activation, sender, API key; then the platform organization sends the portal's example `curl` request, reaches `accepted_by_transport`, the capture shows the expected sender and recipient, `dkimpy` verifies the signature against the published record (and rejects a changed body), and the overview reads `ready`. No script error or policy violation. |
| Stack start | 70 s for the first start with the base images present; 17 s afterwards. Ports on 127.0.0.1 only; `down` left no container, volume, network or state folder. |
| Manual exploration | In Chromium against the same stack: every section loaded; groups, suppression and release, SPF/DMARC check, key rotation and revocation, organization rename and suspend/reactivate, administrator create/disable/enable/reset, domain disable, new recovery codes, password change and sign-out worked, with no error in the application or PostgreSQL logs. Not automated. |
| Development proxy | `npm run dev` with a development backend: sign-in, reload WebSocket and live reload on `127.0.0.1:8090` and `localhost:8090`; all three ports on loopback; stopping it freed the Expo port. |
| Full backend | `dotnet test Rystem.CommunicationServices.slnx -c Release` — Domains.Tests 208 passed; Applications.Tests 581 passed, 2 skipped; total 789 passed, 2 skipped, 0 failed. |
| Frontend | `npm run typecheck`, `npm run build`, `npm run test:dev` 8 passed, `npm test` 73 passed (synthetic responses). |
| Tooling | `python3 -m unittest discover -s tools/e2e` 27 passed; `-s tools/containers` 62 OK, 10 skipped. |

Red runs, followed by green:

| Behaviour | Observed failure |
|---|---|
| Development proxy (T007) | Tests failed on the missing module. |
| Expo on loopback, stopped with the proxy | Found by running it: Expo listened on every interface (`*:8082`) and kept running after `SIGTERM`. Each new test failed before its fix (missing `expoCommand`, then `npx` instead of Node). |
| DNS stub (T008) | Tests failed on the missing module. |
| Role grant files (007 T006, used here) | 2 `DeploymentRoleProvisioningTests` failed on the missing files. |
| Stack driver (T009) | `test_stack.py` failed with `No module named 'stack'`. |
| Provisioning with a missing password | Exited 0 and sent a partial script to the server; the new test failed until the check moved before the pipeline. |
| Browser to mail without mail services (T061) | With the capture stopped the message ended `uncertain` instead of `accepted_by_transport`. |

Not red first: `portal.spec.ts` and `send.spec.ts` were written against the finished product and passed; apart from the run without mail capture, their only earlier failures were in the test tooling (verifier image build on a resolver that fails IPv6 queries; status polled above the 30 requests a minute the public API allows).

Observed, not changed: a relay that cannot be reached leaves the message `uncertain` and it is never retried, as decided in ADR 0052 for failures after the handoff starts.

Limits of this evidence: CI not run (nothing pushed). Password-authenticated database roles only (no Entra tokens); 007 tasks are not marked. One combined process, synthetic DNS and relay, no real authenticator app, Chromium only, no Azure. `tools/containers/check-compose.sh` still fails on this host with `KeyError: 'create_host_path'`; edge smokes not repeated because no edge configuration changed.

CI for `6599a9e` (second factor, readiness, DKIM test serialization) on tag `test-20261224-mfa-2`: `CI` 51590779331, `Frontend CI` 51590779398 and `Azure Terraform validation` 51590779353 passed. The first run on `8381674` (CI 51589335707) failed for one test competing for the DKIM generation slot.

## 2026-12-24 — Tenant relay delivery, delivery units and per-recipient outcomes

| Item | Value |
|---|---|
| Scope | Specification 002 phases 1–4 (T001–T018, T020, T021; T019 open for event append), ADR 0261, schemas 47 and 48, issue #285. Direct-MX is not included and is refused. |
| Revision | Uncommitted working tree on `main`, based on `d14efaf`. |
| Environment | Linux development workspace; .NET SDK 11.0.101; Node 22; Docker; ephemeral PostgreSQL 17 Alpine on tmpfs (1.5 GB; 512 MB filled up), stopped after testing; Chromium. |
| Baseline (T001) | Domains.Tests 208 passed; Applications.Tests 581 passed, 2 skipped (HTML dispatch tests of `c3c3442` included); typecheck, build, `npm test` 73 passed. |
| Full backend | `dotnet test Rystem.CommunicationServices.slnx -c Release` — Domains.Tests 360 passed; Applications.Tests 675 passed, 2 skipped; 0 failed. Release build without warnings. |
| Frontend | `npm run typecheck`, `npm run build`, `npm run test:dev` 8 passed, `npm test` 87 passed (synthetic responses). |
| End to end | `tools/e2e/run-portal-e2e.sh` — 3 passed: the platform relay is saved and tested in the portal, an own relay at `127.0.0.1` is refused, the message reaches the capture and its DKIM signature verifies. |
| SMTP labs | TLS lab 11/11; Postfix and Mailpit labs passed. Run with a CA bundle (`SSL_CERT_FILE`) instead of the system trust store; for Postfix, `dkimpy` came from a temporary virtual environment. |
| Smokes and tooling | `tools/containers/run-smoke.sh`, `run-edge-smoke.sh`, `run-admin-edge-smoke.sh` exit 0; `python3 -m unittest discover` in `tools/containers` 62 OK, 10 skipped, in `tools/e2e` 29 OK. |

Red runs, followed by green:

| Behaviour | Observed failure | Green |
|---|---|---|
| Kinds, relay settings, public addresses (T002, T003) | 76 failed, 227 passed | Domains 303 passed |
| Credential protector (T004) | 13 of 13 failed | 13 passed |
| Transport storage and administration (T005, T006) | 15 failed, 13 passed of 28 | 28 passed |
| Admin NGINX allow list | 8 failures in `test_admin_route_contract.py` | 3 tests passed |
| Delivery portal (T012) | 13 failed, 24 passed | `npm test` 86 passed |
| Reply classification, status, retry (T014) | 57 failed, 303 passed | Domains 360 passed |
| Delivery units and transport (T015, T016) | `Mail.Delivery*` and `RelayDelivery*`: 79 of 79 failed (`NotImplementedException`, missing function `42883`, missing table `42P01`) | passed in the full run |
| Enqueue without a selection (T017) | Expected `409 Conflict`, got `202 Accepted` | passed in the full run |
| Suppression while the relay is unreachable | Expected `NotStarted`, got `RetryRecorded` | passed |
| Transport readiness, backend | 3 failed, 11 passed | 14 passed |
| Transport readiness, portal | 10 failed in `onboarding.spec.ts` | `npm test` 87 passed |
| Stack credential key | `test_stack.py` failed with `KeyError` | `tools/e2e` 29 passed |

Not red first: the test that a DNS refresh between attempts keeps the message (existing behaviour of ADR 0255). Several Phase 4 red runs failed on missing implementation, not on an assertion.

Behaviour changed from the baseline: a relay that cannot be reached no longer leaves the message `uncertain`; it is retried until the retry window ends in `expired`, without an attempt limit.

Limits of this evidence: CI not run (nothing pushed). No real relay or mailbox provider, no Azure, no upgrade of a production database, Chromium only. One earlier full run had a single PostgreSQL connection-slot failure (`53300`) that did not recur (peak 46 connections in a later run). `tools/containers/check-compose.sh` still fails on this host with `KeyError: 'create_host_path'`.

CI for `8f3a705` on tag `test-20261224-e2e-3`: `CI` 51604052386 (including `portal-e2e` against the real backend), `Frontend CI` 51604052444 and `Azure Terraform validation` 51604052357 passed. Two earlier runs failed on the new job only: argument parsing on Python 3.12.3 and the DKIM verifier image not being built in advance.

## 2026-12-24 — Tenant DNS records and guided domain setup (manual mode)

| Item | Value |
|---|---|
| Scope | Specification 005 phases 0, 0b, 1 and 2 (T001–T019), ADR 0262, schema 49, issue #284. No provider connection, plan or DNS write (phases 3–5). |
| Revision | Uncommitted working tree on `main`, based on `e73d7b6`. |
| Environment | Linux development workspace; .NET SDK 11.0.101; Node 22; Docker; ephemeral PostgreSQL 17 Alpine; Chromium. |
| Baseline (T001) | Domains.Tests 360 passed; Applications.Tests 675 passed, 2 skipped; `npm test` 87 passed. |
| Full backend | `dotnet test Rystem.CommunicationServices.slnx -c Release` — Domains.Tests 436 passed; Applications.Tests 721 passed, 2 skipped; 0 failed. |
| Frontend | `npm run typecheck`, `npm run build`, `npm test` 97 passed (synthetic responses), `npm run test:dev` 8 passed. |
| End to end | `tools/e2e/run-portal-e2e.sh` — 4 passed. The new journey copies each record from the screen into the DNS stub, merges an existing SPF record into one, activates DKIM, adds a sender and reaches "Ready to send". |
| Smokes and tooling | `tools/containers/run-smoke.sh`, `run-edge-smoke.sh`, `run-admin-edge-smoke.sh` exit 0 (run with `bash`); `python3 -m unittest discover` in `tools/containers` 62 OK, 10 skipped, in `tools/e2e` 29 OK. |
| Visual check | Italian screenshots at 1280 and 390 pixels from the real-backend journey (not in the repository). |

Red runs, followed by green:

| Behaviour | Observed failure | Green |
|---|---|---|
| Shared lookup (T010, T012) | New lookup tests failed against a stub implementation | 53 passed with the resolver tests |
| Desired records, SPF, status, planner (T004–T009) | 63 failed, 373 passed | Domains 436 passed |
| Records, check and settings API (T011, T013) | 15 of 15 failed (`404`, schema 48) | 115 passed in the filtered run |
| Admin NGINX allow list (T014) | 3 failures in `test_admin_route_contract.py` | passed |
| Portal records and setup (T015–T018) | 10 of 10 failed: no "Set up domain" button | `npm test` 97 passed |
| Narrow Italian screen | The page header overflowed 360 pixels by 3 | fixed in `App.tsx` |

Not red first: `e2e/setup.spec.ts` and the DNS assertions of `run-admin-edge-smoke.sh` were added against the finished behaviour. The portal red run failed on the missing entry button, not on each assertion.

Limits of this evidence: CI not run (nothing pushed). Synthetic DNS and relay; no public zone, real provider or mailbox, so 005-SC-001 and T041 are open. No Azure, no upgrade of a production database, Chromium only. `tools/containers/check-compose.sh` still fails on this host with `KeyError: 'create_host_path'`.

CI for `e73d7b6` (relay selection and retries) on tag `test-20261224-delivery`: `CI` 51624317379, `Frontend CI` 51624317411 and `Azure Terraform validation` 51624317288 passed.

## 2026-12-24 — Portal shell and DNS setup usability

| Item | Value |
|---|---|
| Scope | Frontend only: app shell (header, grouped sidebar or narrow menu, page titles), button hierarchy, DNS summary, honest DNS step state, record ordering and collapsing, copy feedback, same look in every section. No backend, route or edge configuration change. |
| Revision | Uncommitted working tree on `main`, based on `5c1bdba`. |
| Environment | Linux development workspace; Node 22; Docker; Chromium. |
| Baseline | `npm test` 97 passed (synthetic responses). |
| Frontend | `npm run typecheck`, `npm run build`, `npm test` 108 passed (synthetic responses, edge headers from `admin-nginx.conf`), `npm run test:dev` 8 passed. |
| End to end | `tools/e2e/run-portal-e2e.sh` — 4 passed; the guided journey now expects *To complete: SPF, DMARC* before publishing them. |
| Visual check | Italian screenshots from the real backend at 1280 and 390 pixels, one dark theme (not in the repository). |

Red runs, followed by green:

| Behaviour | Observed failure | Green |
|---|---|---|
| Shell, narrow menu, button widths, copy feedback, step state, summary, ordering, collapsing, copy beside value | 12 failed, 7 passed in `shell`, `dns` and `domain-setup` specs | `npm test` 107 passed |
| Ownership record removed after verification | No next action in the summary | `npm test` 108 passed |

Not red first: the keyboard focus and Escape checks in `tests/shell.spec.ts`. The words *Your session is active* were removed; older tests now look for the account in the header.

Limits of this evidence: CI not run (nothing pushed). Chromium only; no screen reader, no other browser or real device, no usability session with a user.

## 2026-12-24 — Portal cleanup, admin edge limits and Azure DNS one-click apply (T020–T040)

| Item | Value |
|---|---|
| Scope | Portal cards, automatic loading and narrow layout; admin NGINX limits; provider port, Azure DNS adapter, connections, zone assignments, preview, apply, worker, Terraform identity, simulated provider of the local stack. Schema 50–52. |
| Revision | Uncommitted working tree on `main`, based on `d32bd13`. |
| Environment | Linux development workspace; .NET 11; ephemeral PostgreSQL 17 on tmpfs; Node 22; Docker; Chromium; Terraform with mocked providers. |
| Baseline | Domains 436, Applications 721 passed / 2 skipped; `npm test` 108; `test:dev` 8; end to end 4. |
| Backend | `dotnet test Rystem.CommunicationServices.slnx -c Release`: Domains 436, Applications 883 passed, 2 skipped, 0 failed. |
| Frontend | `npm run typecheck`, `npm run build`, `npm test` 145 passed, `npm run test:dev` 8 passed (synthetic responses). |
| End to end | `tools/e2e/run-portal-e2e.sh`: 5 passed, the fifth previewing and applying through the real backend and its restricted worker login against the **simulated** provider. |
| Tools and infrastructure | `tools/containers` 62 (10 skipped), `tools/azure` 26, `tools/e2e` 35; DNS stub, simulator and provisioning tests also on Python 3.12.3; admin edge, public edge and image smoke scripts passed; `terraform test` 106 passed, `validate` passed. Nothing applied. |
| Visual check | Italian `dns-v3-*` screenshots at 1280 and 390 pixels from the local stack (not in the repository). |

Red runs, followed by green:

| Behaviour | Observed failure | Green |
|---|---|---|
| Normal portal use behind the edge | 51 of 60 requests refused; `rate-limits.spec.ts` 4 failed | edge smoke and spec passed |
| Connection persistence (T025–T027) | 16 of 16 failed | 16 of 16 |
| Connection HTTP and profiles (T028) | 21 failed | 65 of 65 |
| Connection screen and routes (T029) | 6 of 6 Playwright, 5 route contract failures | passed |
| Zone assignments (T030) | 8 of 8 backend, 2 of 2 Playwright failed | 39 of 39 with connections; 2 of 2 |
| Plans and operations (T032–T034) | 20 of 20 failed | 20 of 20 |
| Profile and HTTP plan/apply (T035–T036) | 4 of 52 failed, after a compile error for the missing profile | 52 of 52 |
| Preview and apply screen (T037) | 6 of 7 failed | 7 of 7 |
| Terraform identity (T031) | first run failed on the unknown database capability | 4 of 4 |
| Simulator, name servers, ordinary build refusing it | stub assertions failed (1 failure, 4 errors); 2 of 2 gate tests saw no refusal; 3 Compose checks failed | passed |
| Consent text and a long section name cut off | 2 Playwright assertions failed | passed |

Red runs of the port, contract suite, bounded scope, Azure adapter and credential protector (T020–T024) were not recorded with counts; only their green results are evidence (88 tests). The first full backend run had 3 failures in older tests (literal schema version, auth grants, platform routes in the CSRF sweep), corrected in the tests. `e2e/dns-apply.spec.ts` was written against the finished behaviour.

Limits of this evidence: CI not run (nothing pushed). **The Azure adapter has never reached Azure**: its stand-ins were written from the REST reference, so sign-in, permissions, etag behaviour and answer shapes are unverified (T042). The simulated provider shares that assumption. No public zone, mailbox, production upgrade or Entra database login; Terraform only against mocks. Chromium only.

## 2026-12-24 — DNS undo and drift, Cloudflare, Route 53 and Google Cloud DNS (T044–T050)

| Item | Record |
|---|---|
| Scope | 005 phase 7 (rollback as a new plan, scheduled drift detection, portal) and then phase 6 (three adapters on a shared HTTP base, credentials, connection forms with least-privilege instructions, ADR 0263). Schema 53–55. |
| Revision | Uncommitted working tree on `main`, based on `12dcfe4`. The tree also held another contributor's uncommitted deployment work (`infra/azure`, `tools/azure`, specs 006/007), not part of this record. |
| Environment | Linux development workspace; .NET 11; ephemeral PostgreSQL 17 on tmpfs; Node 22; Docker; Chromium. |
| Baseline | Domains 436, Applications 883 passed / 2 skipped; `npm test` 145; `test:dev` 8; end to end 5. |
| Backend | `dotnet test Rystem.CommunicationServices.slnx`: Domains 443, Applications 1064 passed, 2 skipped, 0 failed. |
| Frontend | `npm run typecheck`, `npm run build`, `npm test` 159 passed, `npm run test:dev` 8 passed (synthetic responses). |
| End to end | `tools/e2e/run-portal-e2e.sh`: 5 passed (Azure simulator; undo, drift and the new providers are not in this run). |
| Tools | `tools/containers` 62 (10 skipped), `tools/e2e` 35; `tools/containers` also 62 on Python 3.12.3 (`-slim`; the `alpine` image lacks `openssl`); image, edge and admin edge smoke scripts passed. Terraform unchanged by this work, not run. |
| Visual check | Italian `dns-v4-*` screenshots at 1280 and 390 pixels from synthetic responses (not in the repository). |

Red runs, followed by green:

| Behaviour | Observed failure | Green |
|---|---|---|
| Rollback planner, operations and HTTP (T048) | 7 planner, 5 operation and 1 HTTP test failed on stubs | passed |
| Undo screen and edge route (T048) | 3 Playwright tests failed; route contract `1 != 0` | 10 of 10; 3 of 3 |
| Drift (T049–T050) | 8 of 8 failed; HTTP test `KeyNotFoundException 'drift'`; 3 Playwright failed | 8 of 8; passed |
| Three provider adapters against the shared contract (T044–T046) | 110 of 184 failed against stubs; those passing were the Azure and in-memory contracts and the bad-input rejections | 232 of 232 |
| Provider connections, API and worker apply (T047) | 12 of 23 failed; the 11 passing expected a refusal the Azure-only API already gave | 448 of 448 DNS tests |
| Connection forms (T047) | 8 Playwright tests failed | `npm test` 159 |

The first full backend run after both phases had 2 failures: the runtime role guard still expected 52 tables after schema 54 added two. Fixed (54); the focused runs of phase 7 had not covered it.

One contract expectation is weaker for Cloudflare, by design (ADR 0263): its API has no conditional write, so a value added by somebody else between the read and the write is kept beside the platform's instead of reported as a conflict.

Limits of this evidence: CI not run (nothing pushed). **No adapter has reached its real provider**: the stand-ins were written from the API references, so sign-in, the least-privilege permissions and policies shown in the portal, error codes and answer shapes are unverified (T042, T057–T059). Drift timing was not observed over real hours. T051: drift and operations are audited and shown; no events are published because 003 has no outbox yet. Chromium only.

## Azure relay installation (007 GM-A), offline, 2026-12-24

| Item | Value |
|---|---|
| Revision | `12dcfe4` plus the installation files, committed afterwards. |
| Red phase | Mocked `terraform test` for `infra/azure/install` failed on undeclared resources; `test_seed_secrets` and `test_install` failed before their modules existed; the modified-checkout test failed before the check. |
| Green | Terraform 1.12.2: 11/11. `python3 -m unittest discover -s tools/azure`: 48/48. |
| Local rehearsal | Committed application sources, fake identity and vault endpoints, PostgreSQL 17 with TLS: seed, prepare, migrate and grant jobs passed and reran; a role bound to another identity was refused; five workloads started; portal sign-in and public OpenAPI worked and unauthenticated send returned 401; rate limiting followed the real client despite a forged `X-Forwarded-For`; the resolver refused `dnssec-failed.org`. |
| Not exercised | Azure Data Protection, ingress restrictions, certificates, Entra roles, private endpoints. No Azure access; no gate passed. |

CI for `12dcfe4` on tag `test-20261224-azuredns`: `CI` 51662915298, `Frontend CI` 51662915422 and `Azure Terraform validation` 51662915504 passed.

## Portal fields during a section's first load, 2026-12-24

| Item | Value |
|---|---|
| Failure | CI run 51675561564 on `387bd7a`: `dns-apply.spec.ts` waited 3 minutes on a disabled "Register domain" button. The domain field was painted editable, then locked by the automatic load, so text entered in between was lost. |
| Red phase | `domain-list.spec.ts` saw the field editable before it was locked. |
| Green | The first load starts before paint (`useAutoLoad`). `npm test` 160, `npm run test:dev` 8, end to end 5, all passed. |

CI for `58a8483` on tag `test-20261224-fieldlock`: `CI` 51677235805, `Frontend CI` 51677235808 and `Azure Terraform validation` 51677235831 passed.

## Azure first installation readiness, offline, 2026-12-24

| Item | Value |
|---|---|
| Revision | Rehearsal of `6565b3f`; the changes below are in the working tree on top of it, not committed. No file under `src/` or `deploy/` changed. |
| Defect found | With a `rystem` database owned by another role, the committed `db-prepare` job failed (`permission denied for database rystem`). Terraform created that database through Azure, whose owner is not documented. |
| Changes | The prepare job creates the database and checks the owner's grant; a `removed` block keeps an earlier state from deleting it. `dns_providers` selects Azure DNS, Cloudflare, Route 53 and Google Cloud DNS. The installer checks tools, settings, sign-in, permissions, resource group names and the PostgreSQL offer, registers `Microsoft.ContainerService`, retries Terraform once and follows a started job without starting a second one. |
| Red phase | Terraform: `dns_providers` undeclared (4 passed, 1 failed, 10 skipped). `test_database_job` 2 of 4 failed. Database contract test and `removed` block test failed. `test_install`: 35 errors before the preflight existed. |
| Green | Terraform 1.12.2: 15/15, `fmt -check` clean. `python3 -m unittest discover -s tools/azure`: 74/74. |
| Rehearsal, fresh install | Local Docker, images built without BuildKit from committed sources, fake identity and Key Vault, Azurite, PostgreSQL 17 with TLS: seed, prepare, migrate, grant and reruns passed; a role bound to another identity was refused; five workloads ready; portal, send and setup browser tests 4/4; OpenAPI 200, unauthenticated send 401, administration route on the API host 404; rate limit followed the caller despite a forged `X-Forwarded-For`; `dnssec-failed.org` refused; a portal session survived recreation of the applications (key ring in blob storage, wrapped by the vault key). |
| Rehearsal, upgrade | `12dcfe4` applications (schema 52) with data, then the current jobs and applications: migrations 52 to 55, send and setup tests 2/2 on the upgraded database. Between migration and the new revision the previous version answered 503. The database was already owned correctly; the installation files of earlier commits were not replayed. |
| Rehearsal, changes | New database script: created the database on an empty server, reran, and refused one owned by another role. Browser tests 4/4 with all four DNS providers switched on; the portal offered exactly the selected ones. No provider connection was made. |
| Rehearsal differences | NGINX instead of the Azure ingress, no IP restriction, simulated `pgaadauth` functions, stub zones for test domains, self-signed relay with the private relay address allowed, a six second wait after publishing a test record. |
| Not exercised | No Azure access. Ingress restrictions and certificates, private endpoints, managed identities and role propagation, Entra database roles and `CREATE DATABASE` by the administrator, the answers of the permission and PostgreSQL offer checks, registry builds, real DNS providers. One unconfirmed [report](https://github.com/microsoft/azure-container-apps/issues/1804) says Container Apps jobs cannot read secrets of a vault behind a private endpoint; `db-migrate` reads one. No gate passed; CI not run. |

CI for `cbdbdad` on tag `test-20261224-preinstall`: `CI` 51684897966, `Frontend CI` 51684897996 and `Azure Terraform validation` 51684898008 passed. No Azure access; no gate passed.

## Portal message list and test send (002 phase 5), 2026-12-25

| Item | Value |
|---|---|
| Revision | Working tree on `22ca9ea`, not committed. Schema 56, ADR 0265. |
| Red phase | Backend: 10/10 new tests failed on assertions (`Expected: Enqueued, Actual: Forbidden`, `Expected: OK, Actual: NotFound`). NGINX route contract: 3 failures. `messages.spec.ts`: 8/8 failed (no Messages section); the later "coming back to a waiting test" case failed (no status card) before its change. The restricted-role test was added afterwards and was not seen failing. |
| Green, backend | Release, PostgreSQL 17: `Domains.Tests` 443/443, `Applications.Tests` 1075 passed, 2 skipped. |
| Green, frontend | Node 22: typecheck, build, `npm test` 169, `npm run test:dev` 8. |
| End to end | 5/5. A test sent from the portal reached the local relay DKIM-signed; with a wrong relay password the screen named the refusal and, after the repair, the same message was accepted on its retry. |
| Tools and smoke | `tools/containers` 62 (10 skipped), `backup` 2, `e2e` 35, `azure` 74; `run-smoke`, `run-admin-edge-smoke`, `run-edge-smoke` passed (the last failed once with a 502, then passed twice). `check-compose.sh` fails with `KeyError: 'create_host_path'` here, also on unchanged `HEAD` (local Compose 2.40.3). |
| Open | Event timeline of 002-AC-27 (needs the 003 event outbox). CI not run. No Azure access or real relay or mailbox; upgrade from schema 55 with data was not rehearsed. Chromium only. |

## Upgrade from schema 55 to 56 with data, offline, 2026-12-25

| Item | Value |
|---|---|
| Revisions | `22ca9ea` (schema 55) upgraded to `071a934` (schema 56), images built from the commits as the installer stages them. |
| Method | Local Docker rehearsal: jobs and applications taken from each revision's Terraform plan (mock provider), fake identity and Key Vault, Azurite, PostgreSQL 17 with TLS, capture relay. |
| Data at 55 | Two organizations; messages accepted, partly refused, refused, content removed by retention, in handoff when the delivery process was killed, waiting for a retry, never attempted, recipient suppressed and API key revoked while waiting. |
| Upgrade | `seed`, `db-prepare`, `db-migrate`, `db-grant` passed with the old applications running (they answered 503), then the new applications became ready. The planned `GRANT_SQL` differs by the three new functions; the tenant role had none before and all three after. Stored rows were unchanged by the migration. A second run of the jobs passed. |
| Result | Old messages list with their states, only to their own organization. The retried and never-attempted ones were accepted once; suppressed and revoked ones ended `failed`; the one in handoff ended `uncertain` and was not sent again. Portal test sends from both organizations, the status of an old message, the replay of an old request and a new API request worked. No duplicate reached the relay. |
| Not exercised | No Azure access; `install.py` itself was not run (its job order was followed). The old delivery process was stopped during the upgrade, so its behaviour on schema 56 was not observed. |

No defect was found; no code changed.

## Email templates, specification 011 phases 1–5, 2026-12-25

| Item | Value |
|---|---|
| Revision | Working tree on `c5c3163` (schema 56), not committed. Adds schema 57 and 58. No new package. |
| Built | Template language and renderer, HTML position analysis and text fallback, tenant storage and admin API, sending by template ID. Off unless `EmailTemplates:Enabled`. ADR 0266. |
| Baseline (T001) | `Domains.Tests` 443/443, `Applications.Tests` 1075 passed, 2 skipped, Playwright 169/169. |
| Red, engine | 115/115 failed; then 115/115 passed. |
| Red, HTML and text | 135/135 failed; then 137/137 passed. |
| Red, storage and admin API | 17 failed, 1 passed of 18; then 21/21 with the refusal-code tests. NGINX smoke answered 404 before the routes. |
| Red, send | Fingerprint 4/4 failed. 17 new send, dispatch and upgrade tests failed (four first failed inside the test hook and were seen failing again on their assertions); OpenAPI contract 2 of 4 failed. Then 176/176 passed for templates, contract and upgrade. |
| Red, provisioning | 2 Python tests and 1 .NET test failed; then passed. |
| Added after the code | The `param`, DOCTYPE and corrected HTML cases and the lone-surrogate test had no separate red run. The unclosed and nested link cases were checked by removing the closing logic (2 failed) and restoring it. The new portal error codes and texts have no test of their own. |
| Green, backend | Release, PostgreSQL 17: `Domains.Tests` 562/562, `Applications.Tests` 1249 passed, 2 skipped. |
| Green, frontend | Node 22: typecheck, build, `npm test` 169/169, `npm run test:dev` passed. |
| End to end | `run-portal-e2e.sh` 5/5 (the existing portal; templates stay off in that stack). |
| Tools and smoke | `tools/containers` 62 (10 skipped), `azure` 74, `e2e` 37, `psl` 11, `smtp` 6, `backup` 2; OpenAPI validation, `run-smoke`, `run-edge-smoke` and `run-admin-edge-smoke` passed. `check-compose.sh` fails with `KeyError: 'create_host_path'` on this machine, as recorded above for unchanged code; no compose file changed. |
| Not exercised | No templated message in the TLS or Postfix labs, no real relay or mailbox, no mail client rendering. Azure has no template setting; Terraform is not installed here. CI not run. |

## Email templates, specification 011 phases 6, 7 and 9, 2026-12-25

| Item | Value |
|---|---|
| Revision | Working tree on `876bbd6` (schema 58), not committed. Adds schema 59. No new package. |
| Built | Preview and test send (admin API), portal section Templates in English and Italian, `email_templates` in the Azure installer with the grant job, `email_templates` in `infra/azure/network`, `RYSTEM_EMAIL_TEMPLATES` in `deploy/compose.yml`. Templates stay off by default (011-FR-017). |
| Red, backend | Preview, test send, `lists`/`flags` and the NGINX routes: tests seen failing before the code, then passing; counts not recorded. |
| Red, portal | 17 new Playwright tests failed because there was no Templates section, then passed; this shows the screen was missing, not each assertion on its own. |
| Red, packaging | Installer: 2 of 18 Terraform runs and 2 Python tests; network: 2 Terraform runs and 1 Python test; `check-compose.sh` template check (`None` instead of `false`). The refusal of a non-boolean `email_templates` passed before its check existed (unknown setting); seen failing with the check removed. The "off by default" assertions and the grant-role contract test passed from the start, as guards. |
| Red, end to end | Templated part of `send.spec.ts` failed at the templates screen with templates off, then passed. |
| Green, backend | Release, PostgreSQL 17: `Domains.Tests` 562/562, `Applications.Tests` 1260 passed, 2 skipped. |
| Green, frontend | Node 22: typecheck, build, `npm test` 186/186, `npm run test:dev` 8/8. |
| Terraform | Mocked, on copies: `install` 18/18, `network` 108/108. No Azure login or apply. |
| End to end | `run-portal-e2e.sh` 5/5 on the real stack with templates on: create, preview, publish, send with the portal's `curl` request and as a portal test; both reached the capture relay as `multipart/alternative` with an independently verified DKIM signature. |
| Tools and smoke | `tools/containers` 62 (10 skipped), `azure` 79, `e2e` 37, `psl` 11, `smtp` 6, `backup` 2; OpenAPI validation, `run-smoke`, `run-edge-smoke` and `run-admin-edge-smoke` passed. `check-compose.sh` still fails with `KeyError: 'create_host_path'` (local Compose 2.40.3, also without these changes) after the new template checks; a temporary copy tolerating that one key passed entirely. |
| Screens | Italian, desktop and narrow, from the real stack (`tpl-v1-*`); the switched-off page from intercepted answers. |
| Not exercised | No Azure access or cloud apply; no upgrade of an installation from schema 58 with data beyond the automated test; switching the Azure setting on or off on a live installation; real relay or mailbox; mail client rendering; TLS and Postfix labs (T026, T052); browsers other than Chromium. CI not run. |


## DNS workers no longer deadlock with portal requests, 2026-12-25

| Item | Value |
|---|---|
| Failure | CI run 51722657161 on `faf4972`: PostgreSQL `40P01` while the portal read an operation that the provisioning worker was saving. |
| Cause | `rystem_dns_provision_complete` and `rystem_dns_drift_complete` locked the domain, through foreign keys, before the organization; portal requests lock the organization first. |
| Red phase | `DnsWorkerLockOrderTests`: both tests failed with `40P01`. |
| Green | Migration 060 takes the organization first. Release suite: 562 domain tests and 1262 application tests passed, 2 skipped. |

CI for `faf4972`: `Frontend CI` 51722657053 and `Azure Terraform validation` 51722657139 passed; `CI` 51722657161 failed as above.

CI for `bb9168a` on tag `test-20261225-deadlock`: `CI` 51725359222, `Frontend CI` 51725359264 and `Azure Terraform validation` 51725359235 passed.

## Direct-MX delivery, specification 002 phases 6, 9 and 10, 2026-12-25

| Item | Value |
|---|---|
| Revision | Working tree on `0ca8885` (schema 60), not committed. Adds schema 61, the `MailHost` project and its test project. |
| Built | `MailHost` delivery role (direct and relay kinds), direct-MX transport, preflight of sending addresses, limits, warm-up and pause, sender readiness, direct DNS records, admin API and portal (English and Italian), `rystem_delivery` role, `mailhost` image stage, `deploy/compose.delivery.yml`, a delivery host and receiving server in `tools/e2e` ([ADR 0268](../adr/0268-direct-mx-delivery.md)). Direct delivery is off by default. |
| Red, backend | Tests seen failing before the code: domain rules 53 (and host names 4, record purpose 1), persistence 29 (and 1), readiness 6 (worker 1, readiness home 1, DNS records 1), direct transport 51, preflight 28, host 16, admin HTTP 8. |
| Red, portal and tools | 5 of 5 new direct delivery Playwright tests, then two wording cases (accepted by the recipient's server, missing address check service); the admin edge smoke additions; DNS stub and compose tests. |
| Added after the code | A host for relays leaves direct mail queued (seen failing with its routing broken), the organization limit across two hosts (seen failing with the limit raised), and `e2e/direct.spec.ts`, which passed on its first run against the real stack and has no red run. The "Sent today" wording was corrected after its test. |
| Green, backend | Release, PostgreSQL 17: `Domains.Tests` 648/648, `Applications.Tests` 1310 passed, 2 skipped, `MailHost.Tests` 97/97. |
| Green, frontend | Node 22: typecheck, build, `npm test` 193/193, `npm run test:dev` 8/8. |
| End to end | `run-portal-e2e.sh` 6/6. The new journey: platform settings, sending address, all seven checks passing, organization allowed, sender records published in the DNS stub, test message delivered to a local server with verified TLS, aligned return path and a DKIM signature checked independently; an unknown recipient domain refused. |
| Tools and smoke | `tools/containers` 62 (10 skipped), `azure` 79, `e2e` 41, `psl` 11, `smtp` 6, `backup` 2; OpenAPI validation, `run-smoke` and `run-admin-edge-smoke` passed. `run-edge-smoke` failed twice with a 502 on its first upstream request, then passed 5 times; none of its files changed. `check-compose.sh` still fails with `KeyError: 'create_host_path'` (local Compose 2.40.3); a temporary copy tolerating that key passed. |
| Screens | Italian, desktop and narrow, from the real stack (`direct-v1-*`). |
| Not exercised | No real recipient, provider, public DNS, blocklist or address service; no mail left the machine. `compose.delivery.yml` only as configuration, never started. IPv6 delivery over a network; no Postfix lab for direct delivery (T056); no upgrade of a real installation beyond the automated test from schema 60. CI not run. |
| Open | The bounce host check needs a listener the platform lacks until 004. Events wait for the 003 outbox. Relay return-path modes (T035), metrics of the delivery host, Azure packaging. |

## Bounce listener: 004 phases 1, 2 and 6, 002 phase 11, 006 phase 3, 2026-12-25

| Item | Value |
|---|---|
| Revision | Working tree on `299caf0` (schema 61), not committed. Adds schema 62. |
| Built | SMTP command grammar and `DATA` decoder; session engine with `STARTTLS`, limits, PROXY v2 and drain; `mx` role of `MailHost` (`FeedbackOnly`); `IFeedbackReportHandler` with its report reader, two restricted functions and the `rystem_mx` role; certificate files; `deploy/compose.mx.yml`; the listener and a returning server in `tools/e2e` ([ADR 0269](../adr/0269-bounce-listener.md)). The listener is off by default. |
| Existing feedback work | The private DSN channel, `TrustedDsnApplication` and `DsnCollector` are unchanged. Reused: the recipient field parser `DeliveryStatusReportParser`, the bounce table and `rystem_suppression_record`. `DsnMimeExtractor` is too strict for Internet reports and is not used. |
| Red, backend | Tests seen failing before the code: grammar 105 of 111 (6 passed against the stubs), return-path reading 3, certificates 11 of 20, session, TLS, admission, buffer and settings 66 of 67, report handling, role, migration and provisioning (all new behaviour), host, listener, intake and redaction 22, start-up refusals 5 (tightened after they first passed for the wrong reason), Azure role contract 1, a log line for operators 1. |
| Red, portal and tools | Bounce host wording 1, headline of a returned message 1, returning server 3, compose 4; the end-to-end journey failed at "bounce host could not be reached on port 25" before the service existed. |
| Passed on first run | Three load tests (many large messages, node limit, trickling clients): they exercise bounds built in phase 2. |
| Security review | By a second AI agent, not a person: 004 T026 stays open. Found and fixed, each seen failing first: one report could make MimeKit allocate 2 GB or run for 37 s (only the first 128 KiB are parsed now); relay tokens were accepted from the Internet; a forwarded address could suppress the address written to; no deadline for a whole message; idle commands unbounded; temporary space and timeouts too generous. Fixed without a red test: disposal after a failed TLS handshake. Accepted and documented: stalling senders can fill the temporary space; early data under TLS may go unnoticed. |
| Green, backend | Release build with no warnings; `dotnet test` on the solution with `-m:1`: Applications 1362 passed and 2 skipped, Domains 768, MailHost 197. |
| Green, frontend | Typecheck and build pass; `npm test` 194, `npm run test:dev` 8. |
| End to end | `tools/e2e/run-portal-e2e.sh`, 6 of 6. The new part: a delivered message is returned by a server that finds the listener through the published MX, over `STARTTLS` with a verified certificate, an unrelated recipient is refused, the portal shows the message as returned and the address suppressed, and a new send to it is refused. |
| Tools and smoke | containers 62 (10 skipped), azure 79, e2e 46, psl 11, smtp 6, backup 2; `run-smoke`, `run-edge-smoke`, `run-admin-edge-smoke` and the OpenAPI validation pass. `check-compose.sh` still fails here before reaching anything new (`KeyError: 'create_host_path'`, local Compose 2.40.3); a temporary copy tolerating the missing key passes. |
| Screens | Italian, desktop and narrow, from the real stack (`mx-v1-*`). |
| Not exercised | No real provider, recipient, public DNS or inbound port 25; no mail left the machine. `compose.mx.yml` only as configuration, never started. No Postfix peer lab (004 T024), no external open-relay or smuggling scan, IPv6 and PROXY protocol only in tests, no upgrade of a real installation beyond the automated test from schema 61. CI not run. |
| Open | Events (003), complaint reports, metrics export, Azure packaging of both mail host roles and of `rystem_mx` (007 T049). |

## Mailboxes and Full inbound mail: 008 phases 1 to 4, 001 content store and scanner, 004 `Full` mode, 2026-12-25

| Item | Value |
|---|---|
| Revision | Working tree on `27caf8b` (schema 62), not committed. Adds schema 63. Baseline at `bf2adf7`, Release: Applications 1362 passed and 2 skipped, Domains 768, MailHost 197. |
| Built | Encrypted content store (local folder, Azure Blob) and clamd scanner; mailbox, alias, mail user, inbound domain and settings directory with `/api/admin/mail`; IMAP-compatible mailbox store with search and change notification; retention and content removal; `mx` `Full` mode with SPF, DKIM, DMARC, score, block lists and atomic delivery; portal in English and Italian; roles `rystem_mail_access`, `rystem_mail_maintenance` and optional `mx` grants; local stack and journey ([ADR 0270](../adr/0270-mailboxes-and-inbound-full-mode.md)). Everything is off by default. |
| Red, backend and portal | New behaviour was written test first and seen failing before the code: content store and scanner, domain rules, migration and upgrade, role files and guards, mailbox store, maintenance, directory and admin API, sender authentication, inbound store, `Full` mode, runtime profiles, restored database check, admin edge allow list, Azure role contract, stack settings, 8 portal tests and a later link to the DNS setup. |
| Added after the code | Checked by breaking the code and seeing them fail: `Full` mode redaction, a client synchronizing under concurrent writers, polling without a notification, row security on every mail table, the proof time after a DNS refresh, DNS outage at the MX check, quota overflow, scan cancellation. Passed on first run, without a failing run: the mailbox journey `e2e/mail.spec.ts`, the 50 MiB and reordered-chunk content cases, the mutated-message extraction test. |
| Green, backend | Release build with no warnings; `dotnet test` on the solution with `-m:1`, PostgreSQL 17: Applications 1439 passed and 2 skipped, Domains 877, MailHost 217. The first full run had 34 failures: two upgrade tests still expected schema 62 and hand-written test roles lacked the new administration function (both corrected in the tests), and `Concurrent_first_requests_produce_one_message_even_across_a_publish` answered 503 once; it passed six times alone and in the second full run. |
| Green, frontend | Typecheck and build pass; `npm test` 202, `npm run test:dev` 8. |
| End to end | `tools/e2e/run-portal-e2e.sh`, 7 of 7, with the listener in `Full` mode (the direct delivery journey and its returned bounce included). The new journey creates a mailbox in the portal, turns receiving on, checks the MX record in the DNS stub, delivers a message over `STARTTLS`, sees it counted and listed without content, and checks that the stored object does not contain it and that relaying is refused. A first run failed because the new journey and the one-click apply journey used the same organization name. No virus scanner runs in the stack; the journey turns the check off. |
| Tools and smoke | containers 62 (10 skipped), azure 79, e2e 47, psl 11, smtp 6, backup 2, dnssec 11; OpenAPI validation, `run-smoke`, `run-edge-smoke` and `run-admin-edge-smoke` pass. `check-compose.sh` still fails here (`KeyError: 'create_host_path'`, local Compose 2.40.3); a temporary copy tolerating the missing key passes. |
| Screens | Italian, desktop and narrow, from the real stack (`box-v1-*`). |
| Not exercised | No real provider, recipient, public DNS or inbound port 25; no mail left the machine. No real clamd, Azure Blob or Entra identity. No load or latency measurement of `Full` mode or large folders, no independent security review, no open-relay scan, no upgrade of a real installation beyond the automated test from schema 62. CI not run. |
| Open | Mailbox REST API, sending as a mailbox, rules, body-index opt-out, mailbox restore, quarantine, greylisting, ARC, S3, clamd readiness, attachments on the send API, Azure packaging; IMAP and submission are specification 009. |

## Direct delivery screens read one moment (002), 2026-12-25

| Item | Value |
|---|---|
| Revision | Working tree on `6dd6c41` (schema 63), not committed. The fix is part of schema 64. |
| Defect | CI on `4655263` failed in `e2e/direct.spec.ts`: the portal showed "Ready to send" beside "Not checked yet". `rystem_platform_direct_read` read the check results from the statement's snapshot and computed `usable` through a `VOLATILE` function, which takes a newer one. `6dd6c41` only made the journey wait. |
| Same pattern | Found by listing read-only `VOLATILE` functions called by other functions: `rystem_transport_readiness` (`ready` against `missing` and `checked_at`), `rystem_transport_read` and `rystem_transport_selection` (`allow_direct` against `policy_revision`). `rystem_admin_test_sender` calls one too but shows only its result. |
| Fix | `rystem_direct_address_usable`, `rystem_direct_domain_ready`, `rystem_direct_dkim_current` and `rystem_direct_allowed` are `STABLE`. Every writer calls them in a new statement after its locks, so it still sees what was committed before. |
| Red | `DirectReadSnapshotTests` holds each read on an advisory lock inside its permission check, commits the change and releases it: platform read `(usable, checks) = (true, 0)`, sender readiness `ready` without a check time, transport read a new permission with the old revision. |
| Green | The three, plus a reservation that waits for an address being paused and then does not use it (passed before and after: a guard for the writers). 235 direct, delivery, transport, readiness and migration tests pass. |

## Mail programs: 009 phases 1 (app passwords), 2–5 and 008 sending as a mailbox, 2026-12-25

| Item | Value |
|---|---|
| Revision | Working tree on `6dd6c41` (schema 63), not committed. Adds schema 64. Previous round's baseline: Applications 1439 passed and 2 skipped, Domains 877, MailHost 217. |
| Built | App passwords and shared sign-in throttling with the `rystem_mail_auth` role; admin API and portal (passwords, connection settings, EN/IT); `imap` role (IMAP4rev1 with `IDLE`, `UIDPLUS`, `MOVE`, `SPECIAL-USE`, `QUOTA`); `submission` role with STARTTLS and implicit TLS, sender checks, header policy, outbox origin `mailbox` and encrypted content; `rystem_mail_submit` role; local stack, `compose.mail.yml`, `compose.content.yml` ([ADR 0271](../adr/0271-mail-access-app-passwords-imap-and-submission.md), [docs](../docs/mail-authentication.md)). Everything is off by default. |
| Red, sign-in, admin API, portal and tools | Written first and seen failing: app password and SASL `PLAIN`, sign-in and throttling, admin API, 4 portal tests for app passwords, 2 for messages from mail programs, admin edge allow list (4), stack contract (4), the mail hosts' Compose file, the submission database login, content volume of the delivery host and of the application. |
| Red, IMAP | Grammar 100 of 182 failed on stubs; host, protocol and sign-in 74 of 75; folder, message, search, access and concurrency 87 of 89; `IDLE` and extensions 8 of 11. `IDLE` and quota code existed before their tests (red obtained by removing it); redaction and `ID` tests passed on first run. |
| Red, submission | Header rules 47 failed (14 passed on stubs); database layer 33 of 34; submission host 47 of 48; `AUTH` parsing, application dispatch and `MIME-Version` seen failing. Not test first: signing and sending of stored messages (their end-to-end tests failed only because the host did not exist), sign-in timeout, direct 8-bit refusal, shutdown notice on both ports. |
| Security reviews | Two, by AI agents, not a person. Authentication and IMAP: 2 serious (a client not signed in could hold a connection for hours; one `SEARCH` could exhaust memory) and 6 moderate, all fixed test first (23 of 29 host tests and 7 of 39 authentication and store tests red), 2 minor fixed, the account-wide limit left as specified. Submission: no serious; provider control headers (30 red), unbounded temporary space (19 red), slow relay timeouts (3 red), revocation on quiet sessions (13 red) and the missing content folder of the application (1 red) fixed. Administrators reading mail through app passwords is OQ-031. |
| Green, backend | Release build of the solution with no warnings; `dotnet test` on the solution with `-m:1`, PostgreSQL 17: Applications 1513 passed and 2 skipped, Domains 1185, MailHost 508. |
| Green, frontend | Typecheck and build pass; `npm test` 208, `npm run test:dev` 8. |
| End to end | `tools/e2e/run-portal-e2e.sh`, 7 of 7. The mail journey creates an app password in the portal, delivers a message, reads it with `imaplib` (personal and shared folders), is refused as a sender that is not set up, sets up DKIM and the sender in the portal, replies over `STARTTLS` with `smtplib`, finds the reply in the capture with a valid DKIM signature, and sees the revoked password refused. It passed on its first run. A first full run failed in `send.spec.ts`, which counted every captured message; it now counts its own sender's. |
| Client libraries | MailKit (IMAP and SMTP) in the backend tests; Python `imaplib` and `smtplib` end to end. |
| Tools and smoke | containers 62 (10 skipped), azure 79, e2e 50, psl 11, dnssec 11, smtp 6, backup 2; OpenAPI validation, `run-smoke`, `run-edge-smoke` and `run-admin-edge-smoke` pass. `check-compose.sh` still fails here (`KeyError: 'create_host_path'`, local Compose 2.40.3, unchanged files); a temporary copy tolerating the missing key passes. |
| Screens | Italian, from the portal with intercepted answers (`imap-v1-*`). |
| Not exercised | No Outlook, Thunderbird, Apple Mail or phone; no public certificate, DNS, provider or Azure. `compose.mail.yml`, `compose.content.yml` and the delivery volume only as configuration. No load, sizing or `imaptest` run; very large folders and full-size messages through a slow relay not measured. CI not run. |
| Open | OIDC with `OAUTHBEARER`/`XOAUTH2` and self-service passwords; autoconfig, Autodiscover and SRV records; `CONDSTORE`, `QRESYNC`, `IMAP4rev2`; alias senders, local failure notice, DSN, `SMTPUTF8`; Azure packaging and managed identity of the mail hosts; 007 host contract; interoperability gate (009-P7). |

CI for `d665e0b` on tag `test-20261225-imap`: `CI` 51834782187, `Frontend CI` 51834782099 and `Azure Terraform validation` 51834782120 passed.

## App-password notice (OQ-031), unsubscribe headers (002 phases 7–8, 011 phase 8) and mail events (003 phases 1–3), 2026-12-25

| Item | Value |
|---|---|
| Revision | Working tree on `33a0e1f` (schema 64), not committed. Adds schemas 65 to 68. Baseline (003 T001): the previous round, Applications 1513 passed and 2 skipped, Domains 1185, MailHost 508, `npm test` 208, end to end 7 of 7. |
| Built | OQ-031: password and mailbox notice in one transaction, refused without a mailbox or storage; notice on revocation best-effort. Aligned relay return path (002 T033, T035). `unsubscribe` option with `List-Unsubscribe` headers, hosted RFC 8058 one-click endpoint, templated links, portal lists and public address (002 T037–T040, 011 T043–T047). Event outbox written by triggers, recipient states and `events` in the public API, administrator timeline ([ADR 0272](../adr/0272-mail-event-outbox.md), 003 T001–T012, 002 T019, T022, T053). |
| Red, OQ-031 and unsubscribe | Seen failing before the code: notice 8 of 8, portal app passwords 5, return path alignment 4 of 7, unsubscribe domain rules 11 of 43, unsubscribe delivery 8 of 11, templated send 6 of 35, OpenAPI contract 2 of 4. |
| Red, events | Event contract 4 of 4; outbox and producers 12 of 12 (tables missing); polling HTTP 4 of 4; OpenAPI contract 2 of 4; portal timeline 2; public edge 404 on the events path. |
| Added after the code | Checked by breaking the code and seeing them fail: event retention, administrator event read and detail (2), events of feedback reports (2). Passed on first run, without a failing run: the upgrade from schema 64 with data (`EventMigrationTests`) and `Unsubscribing_concerns_one_sender_and_counts_against_no_send_limit`. |
| Found by the final runs | The tenant role check expected 40 tables for a list of 43: with the grants of `deploy/database` the application would not have started. Targeted tests had not covered it; the end-to-end stack did. Five older tests were stale (a repaired migration 058 brings back the old enqueue signature, role lists without the unsubscribe functions, status member list, grants of a schema 39 deployment). The end-to-end mail journey expected one message and now also finds the notice. All corrected. |
| Green, backend | Release build with no warnings; `dotnet test` on the solution with `-m:1`, PostgreSQL 17: Applications 1587 passed and 2 skipped, Domains 1249, MailHost 508. After that run one line (`rystem_api_key_outbox_status` marked `STABLE`) was added to migration 068; the build and 62 event, status, role, upgrade and contract tests were run again. |
| Green, frontend | Typecheck and build pass; `npm test` 215, `npm run test:dev` 8. The last test (an open message keeps its timeline after a list refresh) was seen failing first. |
| End to end | `tools/e2e/run-portal-e2e.sh`, 7 of 7. The sending journey now sets the public address, sends with a hosted link, checks the headers and that DKIM covers them, opens and one-clicks the link through the public edge, gets `recipient_unsubscribed` on the next send, reads the events by API and sees the list and the timeline in the portal. The mail journey reads the app-password notice over IMAP. |
| Tools and smoke | containers 62 (10 skipped), azure 79, e2e 50, psl 11, dnssec 11, smtp 6, backup 2; OpenAPI validation, `run-smoke`, `run-edge-smoke` and `run-admin-edge-smoke` pass. `check-compose.sh` still fails here (`KeyError: 'create_host_path'`, local Compose 2.40.3); a temporary copy tolerating the missing key passes. |
| Screens | Italian, `ev-v1-*`: timeline desktop and narrow and unsubscribed list from the real stack; the app-password statement from the portal with intercepted answers. |
| Not exercised | No real mail provider, so no real one-click from a provider and no real relay with an aligned return path; no public DNS, certificate or Azure; no upgrade of a real installation beyond the automated test from schema 64. No load measurement of the event triggers or of polling, no independent security review. CI not run. |
| Open | Webhooks (003 phases 4–9); complaint reports, so `email.complained` has no producer; DNS events (005 T051), which need an amendment of the 003 catalog; 002 T036. |

## Optional mail server on the Azure installation (007 phase 13, T083–T089), 2026-12-26

| Item | Value |
|---|---|
| Revision | Working tree on `000ca30` (schema 68), not committed. No new migration. |
| Built | `mail_server` setting, off by default: one Linux VM with `mx`, `imap`, `submission`, optional `delivery`, ClamAV and a resolver; security group, static address, certificates, reverse DNS; managed database identities for the mail hosts and mail maintenance; content container and key; `pg_trgm` for every installation; install, update and removal in `tools/azure/install.py` ([ADR 0264](../adr/0264-azure-relay-installation-economy-access.md) amendment, [docs](../docs/azure-install.md#mail-server-optional)). |
| Red | The managed identity tests of the mail hosts were written first. The two fixes found by the rehearsal were seen failing first: a start after a crash (the secret path was a folder) and stopping a server whose unit had failed. No failing-run counts were kept for the other Terraform, installer and script tests, so none are claimed. |
| Green | Release `dotnet test` on the solution with `-m:1`, PostgreSQL 17: Applications 1588 passed and 2 skipped, Domains 1249, MailHost 520. `tools/azure` 105. `terraform fmt`, `validate` and `test` of `infra/azure/install` 28 of 28 (mocked provider, Terraform 1.12.2). `tools/e2e/run-portal-e2e.sh` 7 of 7. |
| Rehearsal setup | Local Docker. The real `install.py` and `mail.sh`; applications and jobs from mocked Terraform plans; the VM as a privileged `ubuntu:24.04` container with systemd, 8 GB and its own Docker. Stand-ins for the Azure CLI, metadata service, Key Vault, registry token exchange and Entra database principals; Pebble for Let's Encrypt; PostgreSQL with TLS; Azurite for Blob. |
| Rehearsal, installs | Passed: relay only; mail added to it; first install with mail; rerun of a mail installation; removal (refused without `--remove-mail-server`; with it the VM went and stored objects and mail domains stayed). Update of a relay installation of `22ca9ea` (schema 55) with data to the working tree: row counts kept, search extension and index created, the old portal session still signed in; then the mail server was added. |
| Rehearsal, mail | A private copy of the browser mail journey: virus test signature refused (`550 5.7.1`), delivery into encrypted Blob storage, IMAP on 993, sending on 465 and 587 with a DKIM signature verified independently, revoked password refused. Direct delivery: seven checks passed, verified TLS, DKIM, a returned report processed; the blocklist was stubbed, real lookups timed out from this machine. |
| Rehearsal, operations | Renewed certificate served without restart; reboot and hard stop of the VM; scanner limits effective; metadata service unreachable from the scanner and the resolver; 37 of 120 database connections at light load. |
| Found by the rehearsal | The two faults of the "Red" row, both fixed. Everything else that failed was a fault of the stand-ins or of the private test copy. |
| Not exercised | No Azure subscription, so no real identities, vault, Blob, registry, Entra database login, security group, reverse DNS or run command. No real Let's Encrypt, public DNS, external provider or desktop or phone mail program. Outbound port 25 and the server reaching its own public address on port 25 are unverified. No load test, no independent security review. CI not run. |
| Open | T090 (real subscription), T091 (alerts, served certificate expiry, restore drill). |

## Page of mail users, identity provider sign-in and automatic settings (009), 2026-12-26

| Item | Value |
|---|---|
| Revision | Working tree on `32106d5` (schema 68), not committed. Adds schema 69. |
| Built | Public page `/user` (EN/IT) with one-time codes and OpenID Connect sign-in; own app passwords and connection settings; `OAUTHBEARER`/`XOAUTH2` on IMAP and submission; portal configuration of identity providers, links and codes; autoconfig, Autodiscover and SRV records, shown and written by the DNS providers; `MailUser` runtime profile, NGINX edge and database role; public application on the Azure installation ([ADR 0273](../adr/0273-mail-user-page-identity-providers-and-discovery.md), [docs](../docs/mail-user-page.md)). |
| Red | Seen failing before the code: user page and identity panels 14 (Playwright); unlinked identifier kept out of the address 7; SRV backend 16, portal 14; user edge smoke; end-to-end stack definition 5; Azure mail-server release run and 2 installer tests; security findings 9 (backend), 2 (domain), 2 (portal). No failing counts are recorded for the domain rules, provider client, HTTP API, token sign-in and discovery, so none are claimed. |
| Added after the code | The fuzzing of the two bearer SASL formats and the SRV answer of the DNS stand-in. |
| Security review | One read-only review by a separate AI agent of the public surface and OIDC: no critical or high finding; one medium (unbounded notices and rows by create/revoke) and six low (throttle lockout, provider marked unavailable by an aborted request, the page's ID token usable as a mail token, trusted proxy not required, unlinked identity linked again by address, notice wording). All fixed. Not a review by a person. |
| Found by the final runs | The new test fixture did not close its hosts, so the full run failed 240 tests with `too many clients`; fixed in the fixture. |
| Green, backend | `dotnet test -c Release -m:1` on the solution, PostgreSQL 17: Applications 1763 passed and 2 skipped, Domains 1305, MailHost 548. |
| Green, frontend | Typecheck and build pass; `npm test` 236, `npm run test:dev` 8. |
| Azure (offline) | `tools/azure` 105; `terraform test` of `infra/azure/install` 28 of 28 (mocked provider, Terraform 1.12.2). |
| Tools and smoke | e2e 59, containers 64 (10 skipped), psl 11, dnssec 11, smtp 6, backup 2; `run-smoke`, `run-edge-smoke`, `run-admin-edge-smoke` and `run-user-edge-smoke` pass. `check-compose.sh` still fails here (`KeyError: 'create_host_path'`, local Compose 2.40.3); a temporary copy tolerating the missing key passes. |
| End to end | `./tools/e2e/run-portal-e2e.sh`: 8 of 8, including the user page with one-time code and sign-in against the synthetic identity provider, a mail client signing in with a token, and a real lookup of the SRV records in the DNS stand-in. |
| Not tried | Real identity providers, real mail programs (tokens or automatic settings), real DNS provider APIs for SRV, and any Azure deployment of the public page. |

CI for `2487709` on tag `test-20261226-userpage`: `CI` 51908337559 failed, `Frontend CI` and `Azure Terraform validation` passed. Two intermittent failures: the delivery role checked its database settings only while the host was starting, so the test host could report a disposed object instead of the reason; the user page journey looked for one "Revoked" label although the mail journey had already revoked a password of the same user, and passed locally only when it looked before the second label appeared. Fixed in `76d9cd8` (the new `A_wrong_setting_stops_a_role_before_anything_starts` failed for delivery first; MailHost 552 passed, end-to-end 8/8). CI on tag `test-20261226-userpage-2`: `CI` 51912212563, `Frontend CI` 51912212675 and `Azure Terraform validation` 51912212694 passed.

## The application runs in several copies (007 phase 14, T092–T094), 2026-12-26

| Item | Value |
|---|---|
| Revision | Working tree on `e2caecf` (schema 69), not committed. Adds schema 70. |
| Built | For AKS round 1 ([ADR 0274](../adr/0274-azure-kubernetes-installation-and-scaling.md), [docs](../docs/scaling.md)): drain of the web dispatcher, delivery and listeners with probes answering meanwhile; probes on the delivery role; shared key ring required on Kubernetes; `AzureIdentity:Mode=WorkloadIdentity`; bounded database pools; `/metrics/scaling`; translated egress; direct mail left to hosts whose checks pass; checks of hosts that are gone removed. No Helm chart, AKS Terraform or installer. |
| Found | Stopping the web dispatcher cancelled the SMTP handoff in flight: the peer had the message and it was recorded `uncertain`. The mx health port closed before the listener had drained. A delivery replica with failing address checks deferred mail that another one could send. |
| Red | Seen failing before the code: web dispatcher drain, its setting and its backlog figure (3); translated sending address, direct-mail turn, cleanup of gone hosts and schema 70 (4); mail host drain, probes, figures, drain setting and translated egress (11); pool sizes, identity settings, readiness while stopping and the Kubernetes key ring (failures seen, not counted). Checked against the code removed again: the delivery drain with a real server (connection refused) and the workload identity token exchange. |
| Passed at first run | A session started on one replica continues on another with a shared ring; two dispatching replicas send every message once. |
| Green, backend | `dotnet test -c Release -m:1` on the solution, PostgreSQL 17: Applications 1797 passed and 2 skipped, Domains 1305, MailHost 565. |
| Tools and smoke | containers 64 (10 skipped), e2e 59, `tools/azure` 105, backup 2; `run-smoke`, `run-edge-smoke`, `run-admin-edge-smoke` and `run-user-edge-smoke` pass. `check-compose.sh` still fails here (`KeyError: 'create_host_path'`, local Compose 2.40.3); a temporary copy tolerating the missing key passes. |
| End to end | `./tools/e2e/run-portal-e2e.sh`: 8 of 8. The frontend did not change; its own checks were not rerun. |
| Not tried | Any Kubernetes cluster, Azure subscription, workload identity against Entra ID, NAT gateway, KEDA or Prometheus, load test, independent review, CI. |

## Helm chart, AKS Terraform and installer (007 phases 11 and 14, T070–T072), 2026-12-26

| Item | Value |
|---|---|
| Revision | Working tree on `f2e9afe` (schema 70), not committed. No change under `src/`. |
| Built | `deploy/helm/rystem-mail` with value schema; `infra/azure/aks`; `tools/azure/install.py` with the `economy` and `high-availability` presets; init container that reads Key Vault; non-root scanner image ([ADR 0275](../adr/0275-aks-chart-terraform-and-installer.md), [docs](../docs/azure-install.md)). Removed `infra/azure/install` and its mail VM script and tests. |
| Red | Chart, Terraform, installer and tool tests were written before the code; counts were not recorded. Recorded: mistyped chart values accepted (9 cases), mail removal deleting addresses still held by the load balancer (1), workflow guard (3). The probe test was added after the code and passed at first run. |
| Green, offline | `tools/azure` 115 with Helm 3.19.0; chart and installer tests also with Helm 4.3.3; `terraform test` of `infra/azure/aks` 6 of 6 (mocked provider, Terraform 1.12.2); e2e tools 59, containers 64 (10 skipped), psl 11, dnssec 11, backup 2. Backend suite not rerun (no source change); compose end to end not rerun (nothing it uses changed). |
| Rehearsal setup | kind, Kubernetes 1.36.4, one worker, Cilium 1.20.6, MetalLB, metrics-server, cert-manager 1.22.0, KEDA 2.21.2, workload identity webhook. The real `install.py` with stand-ins for `az` and `terraform`; stand-ins for Entra ID, Key Vault, Blob (Azurite), PostgreSQL 17 with TLS, DNS and the relay; a private CA instead of Let's Encrypt. Economy preset only. |
| Rehearsal, installs | Passed: without mail; with mail; adding mail to an installation with data (row counts kept); recovery of an interrupted and of a failed release; mail removed and added again (stored entries, mailboxes and domains kept); direct delivery switched on; a fresh install and a maintenance update with Helm 4 after the autoscaler had changed the replicas. |
| Rehearsal, journeys | The six browser and mail journeys passed against the final chart: portal, API send, guided setup, receive with SPF pass from the client's real address, IMAP, submission with verified DKIM, user page with OpenID Connect. |
| Rehearsal, scaling | API 1 → 3 → 1 under load; IMAP 1 → 3 → 1 on open connections. Direct delivery backlog and every scaling figure read by KEDA through the network policy. |
| Rehearsal, pods removed | mx, imap, submission and dispatch deleted five times gracefully and four times by force during slow transfers: every acknowledged message was there (44 received, 42 IMAP APPEND, 47 submissions relayed), none twice. |
| Rehearsal, operations | Renewed certificates served by all seven listeners without restart. Portal allow list enforced by the load balancer and by NGINX alone; API rate limit per client address. Only delivery reached port 25, only portal and dispatch the relay port, only the mail listeners the scanner. Clean mail accepted, virus test file refused (`550`), scanner stopped: `451`. Translated egress check passed (`address_confirmed`). |
| Found by the rehearsal | Missing resolver address on api, dispatch, retention and user page; certificates without `serverAuth`; an interrupted release locking the next run; a failed first release taken for an installation; KEDA 2.19 adding up the connections of other services ([kedacore/keda#7641](https://github.com/kedacore/keda/issues/7641)), so the installer brings KEDA 2.21.2. All fixed. Found while writing the docs: `--remove-mail` would have failed on Azure; fixed. |
| Not tried | Any Azure subscription or AKS: no `terraform plan` or apply, workload identity against Entra ID, private endpoints, client address through the Azure load balancer, Let's Encrypt DNS-01, reverse DNS, port 25 through the NAT gateway. The high-availability preset, several nodes, zones, node drain and the node autoscaler were not rehearsed. No external mail provider or program, load test, independent review or CI run. |
| Open | T073 (cluster acceptance script in CI), T074, T075, T090. |

CI for round 1 (`f2e9afe`) on tag `test-20261226-replicas`: `CI` 51925612429, `Frontend CI` 51925612427 and `Azure Terraform validation` 51925612400 passed.

## Marketplace SaaS through Licensing Hub, first slice (013, #295), 2026-12-26

| Item | Value |
|---|---|
| Revision | Working tree on `9a5f880` (schema 70), not committed. Adds schema 71. Licensing Hub `1409a2f`, used read-only. |
| Built | Marketplace mode, off by default: signed hub webhook, one organization per subscription, Microsoft sign-in, sending only while active, usage per meter and consumption tag, the hub's cost in PAU, portal in English and Italian, chart, Terraform, installer ([ADR 0276](../adr/0276-marketplace-saas-through-licensing-hub.md), [docs](../docs/marketplace.md)). |
| Red | Tests were written and seen failing before the code. Recorded for the meters and cost change: backend 34, portal 12 of 22, hub stand-in 1, chart and installer 4, UTC dates 1, period of the allowance 1, date of a fee-only day 1. Counts of the earlier red runs were not recorded. |
| Review | Independent security review of webhook, provisioning and sign-in, before the meters and cost change: findings fixed test first; what stays open is in [security](../docs/security.md) and OQ-033. |
| Green, backend | `dotnet test -c Release -m:1` on the solution, PostgreSQL 17.10: Applications 1924 passed and 2 skipped, Domains 1354, MailHost 566; build without warnings. |
| Frontend | Type check, build, 259 browser tests, 8 development-server tests. |
| Tools and smoke | `tools/azure` 131, containers 66 (10 skipped), e2e 69, psl 11, dnssec 11, smtp 6, backup 2; `terraform test` of `infra/azure/aks` 8 of 8 (mocked provider); OpenAPI check passes; `run-smoke`, `run-edge-smoke`, `run-admin-edge-smoke` and `run-user-edge-smoke` pass. `check-compose.sh` fails here as before this work (`KeyError: 'create_host_path'`). |
| End to end | `./tools/e2e/run-portal-e2e.sh`: 12 of 12, with stand-ins for the hub and Entra ID. |
| Rehearsal setup | The platform stack against the real local hub stack, from a private copy changed only to run here (web port, web build image, one WireMock mapping for reinstatement, a name claim), with a TLS proxy between them. Microsoft and Entra ID were emulators. |
| Rehearsal, purchase and states | Before the meters and cost change: hub webhook test 200; purchase created the organization, active; 3 recipients gave quantity 3, included 2, billable 1, 2 PAU, and a replay was not counted; suspension while the hub was unreachable refused sending and the usage it refused (`409`) was kept; after reinstatement 6 accepted and 6 recorded; a consumption-only plan gave 2 billable and no allowance; a cancellation with the hub webhook off was found in 10 seconds. |
| Rehearsal, cost | Reports of 3, 2 and 1 emails showed 2, 4 and 2 PAU. One day was moved back in the private hub database so that the hub could close it: 5 emails, 2 included, 3 billable, 6 PAU, and 99 PAU accepted by the Microsoft emulator (due 99.5483871); the next day 1 email, 2 PAU. The portal matched the hub's reconciliation, read twice in about ten minutes. |
| Rehearsal, final code | Suspended and cancelled refused sending (`403`) and kept the figures; a consumption-only plan showed 2 emails, 4 PAU and kept sending. No `fail:` line and no key in the application log. |
| Screenshots | `/root/.cache/rystem-screens/mkt-v1-*`, Italian; the sign-in and organization-choice pictures are from the first rehearsal. |
| Hub moved | The hub branch went to `14d5cc0` during the work: fee optionally charged at the start of the month, new `fee` and `feePau` fields. Not rehearsed; the client reads only the fields it knows, and the new ones are not shown (OQ-034). |
| Found, hub contract | Usage accepted before a suspension or cancellation and reported after it is refused (OQ-032). No period is returned when there is no term and no allowance. No PAU total for a period. The local emulator does not answer a `Reinstate` operation. |
| Not tried | Entra ID (including the `amr` optional claim), the production hub, the Azure Marketplace and Microsoft's metering, any Azure deployment or upgrade of a real database, load, CI. |

CI for `9a5f880` (AKS installation) on tag `test-20261226-aks`: `CI` 51971766055, `Frontend CI` 51971766072 and `Azure Terraform validation` 51971766094 passed.

## Services inside an organization (014, #295), 2026-12-26

| Item | Value |
|---|---|
| Revision | Working tree on `92cb311` (schema 71), not committed. Adds schema 72. Licensing Hub `14d5cc0` contract read, the hub not run. |
| Built | Services of an organization, each with its own domains, senders, groups, keys, templates, mailboxes, aliases, messages and usage, the boundary enforced by the database; portal in English and Italian; usage per service as a quantity; the hub's monthly fee shown as returned ([spec](014-organization-services/spec.md), [ADR 0277](../adr/0277-services-inside-an-organization.md)). |
| Red | Recorded: per-service usage and fee in the backend, admin edge routes (34 failures), hub stand-in fee (1), another service's sender in a template test (1), billing wording (5). For schema, services API and sending tests no red run was recorded; message list filter, cross-service template test, submission admission and the archived answer of a template test were checked by breaking the code. Portal tests of services were written before the screens but run against the old screens only afterwards (they failed). |
| Review | Independent read-only isolation review: nothing critical, high or medium. Low: a template test answered another service's sender differently from an unknown one (fixed, test first); an archived service still allows changes to group members, alias destinations and receiving settings (kept, now said in 014-AC-08). |
| Green, backend | `dotnet test --configuration Release -m:1` on the solution, PostgreSQL 17: Applications 1971 passed and 2 skipped, Domains 1354, MailHost 566; no warnings. |
| Earlier runs | 37 failures, all from test setup (restricted-role grant lists, upgrade tests using the new stores on an older schema), fixed. Then 5 `out of shared memory` with the default `max_locks_per_transaction` (64) on 16 cores (a fresh migration holds about 459 relation locks, about 13 new in 072), and the grant-files test timing out in its cleanup `DROP DATABASE` while checkpoints took minutes on this disk; it passes alone. |
| Test server of the final run | Disposable, `max_locks_per_transaction=256`, `fsync=off`, `full_page_writes=off`. CI uses the defaults on fewer cores and has not run this. |
| Frontend | Type check, build, 272 browser tests, 8 development-server tests. |
| Tools and smoke | `tools/azure` 131 (Helm 3.19.0), containers 68 (10 skipped), e2e 70, psl 11, dnssec 11, smtp 6, backup 2; OpenAPI check passes; `run-smoke`, `run-edge-smoke`, `run-admin-edge-smoke` and `run-user-edge-smoke` pass. `check-compose.sh` fails here as before this work (`KeyError: 'create_host_path'`). Terraform tests not rerun (no Terraform change). |
| End to end | `./tools/e2e/run-portal-e2e.sh`: 13 of 13. New: one organization with two services, each key refused (`403`) on the other's sender, messages by service, archive (`403 service_archived`) and restore; marketplace journey shows the fee and the split by service. |
| Screenshots | `/root/.cache/rystem-screens/srv-v1-*`, Italian, desktop and narrow, of the built portal with synthetic answers. |
| Not tried | Upgrade of a real or large database, any Azure deployment, the real Licensing Hub with services or fee, load, CI. |

CI for `1b1c68f` on tag `test-20261226-marketplace`: `CI` 52007477785 failed in one test (`Two_dispatching_replicas_send_every_message_once`: two copies in one test process share the single signing slot of ADR 0027). Fixed in `92cb311` (before: 2 failures in 8 runs on two processors; after: 0 in 25). CI on tag `test-20261226-marketplace-2`: `CI` 52011203626, `Frontend CI` 52011203597 and `Azure Terraform validation` 52011203490 passed.

## Sending limits, pause for abuse and late usage (015, 013, #295), 2026-12-27

| Item | Value |
|---|---|
| Revision | Working tree on `e87841c` (schema 72), not committed. Adds schema 73. Licensing Hub `307996f`: source read only, not run. |
| Built | Recipients per hour, per 24 hours and per message, enforced by the database at every acceptance, a smaller allowance for new organizations, operator defaults and per-customer figures; automatic pause from delivery results, manual pause, operator-only release; portal in English and Italian; refusal counters and one warning per automatic pause ([spec](015-sending-limits/spec.md), [ADR 0278](../adr/0278-sending-limits-and-abuse-pause.md)). Marketplace usage batched by UTC day and by the instant of a stop, retried inside the hub's windows, usage never billed and `latePau` shown ([spec](013-marketplace-saas/spec.md) AC-24 to AC-28, [ADR 0276](../adr/0276-marketplace-saas-through-licensing-hub.md)). The test of the old rule (cancelled usage retried once a day) was removed; AC-27 replaces it. |
| Red | Recorded runs before the code, by failing test: limits at acceptance 11, public API refusals 3, pause 24, operator and customer endpoints 6, a refused sender taken for a missing mailbox 4, endpoint codes and their counter 6, signals and concurrency 5, late usage 12 and then 2, admin edge routes (6 failures), metrics collector 1, portal 10, portal late usage 2, OpenAPI 1. |
| Checked after the code | Three backend tests had no red run; each was seen failing with the code broken on purpose: upgrade from 72 keeps organizations standard, lock entries of a new database, only a `409` is definitive. The end-to-end journey was written after the code. |
| Review | Independent read-only review by a separate AI agent: one serious, three moderate, four minor. Seven fixed test first (11 failing tests), among them: answers of a customer's own relay count neither way, reports about one message of several recipients count for half at most, a paused organization's taken mail is not handed over, a message that no longer fits is refused before scan and storage. Left open: the operator's list stops at 500 organizations and has no search (in the spec). |
| Found by the end-to-end run | The operator's sending actions answered an empty `200` and the portal showed "Service unavailable"; now `204` (3 tests failed first). |
| Green, backend | `dotnet test -c Release -m:1`, PostgreSQL 17 with default settings, database and tests on 4 processors: Applications 2048 passed and 2 skipped, Domains 1354, MailHost 570; build without warnings. |
| Earlier run | One failure from run setup: the restore verifier, started with `RESTORE_VERIFY_APPHOST` as in CI, did not find the .NET runtime on this machine (exit 131). The final run points the variable at a wrapper that sets `DOTNET_ROOT`. |
| Locks | A new database is migrated holding about 1,160 lock entries (sampled during `MigrateAsync`), with the default `max_locks_per_transaction`. |
| Frontend | Type check, build, 285 browser tests, 8 development-server tests. |
| Tools and smoke | `tools/azure` 131 (Helm required), containers 68 (10 skipped), e2e 70, psl 11, dnssec 11, smtp 6, backup 2; OpenAPI check passes; `run-smoke`, `run-edge-smoke`, `run-admin-edge-smoke` and `run-user-edge-smoke` pass. `check-compose.sh` (failed here before this work, `KeyError: 'create_host_path'`) and Terraform tests (no Terraform change) not rerun. |
| End to end | `./tools/e2e/run-portal-e2e.sh`: 14 of 14. New: an organization is refused over its hourly limit (`429`), paused (`403 sending_paused`), told why, and released. |
| Screenshots | `/root/.cache/rystem-screens/lim-v1-*`, Italian, desktop and narrow, of the built portal with synthetic answers. |
| Not covered | Spam complaints and feedback loops are not ingested and there is no content filtering (follow-ups in the spec). |
| Not tried | The rehearsal of cancel-then-report and suspend-then-reinstate against a real local Licensing Hub was not done. Upgrade of a real or large database, any Azure deployment, load, CI. |

CI for `e87841c` (services) on tag `test-20261227-services`: `CI` 52031822544, `Frontend CI` 52031822713 and `Azure Terraform validation` 52031822517 passed.

CI for `6df41e0` on tag `test-20261227-limits`: `CI` 52057492915 failed in one test, `A_new_database_is_migrated_within_the_lock_table_of_the_smallest_server` (1,657 entries, limit 1,600). The same schema holds 1,160 entries on PostgreSQL 17.10 (Alpine, used locally) and 1,628 on 17.11 (Debian, used by CI), mostly extra object locks. The limit of the test is now three quarters of the 3,200 entries of a 50-connection server, and CI raises `max_locks_per_transaction` of its test database, whose parallel test classes came close to the default table. The presets use servers with 429 connections or more.

CI for `d42413a` on tag `test-20261227-limits-2`: `CI` 52059760612, `Frontend CI` 52059760507 and `Azure Terraform validation` 52059760593 passed.

## Rehearsal with the real Licensing Hub (013), 2026-12-27

| Item | Value |
|---|---|
| Revision | Platform `edf0d2c` (schema 73) plus the two fixes below, not committed. Licensing Hub `feat/marketplace-saas-metering` `307996f`, run from a private export. `fix/e2e-portal-navigation` `7788b70` merges into it with no conflict (private clone) and the merged web image builds; its end-to-end tests were not run. |
| Setup | Both local stacks on Docker: the hub with its Entra and Microsoft emulators, the platform with the stand-in hub replaced by a TLS proxy to the real one and a relay that can refuse recipients. Bundles: 2,900 PAU fee `upfront_subscription_month`, 5 included, 2 PAU each; and 2 PAU each on consumption; both `wholePauOnly`. Late window 3 minutes instead of 4 hours. |
| Shortcuts | The day of the two active subscriptions was closed by moving their records in the private hub database one day back. The platform's next read of the days was brought forward in its database. |
| Purchase to cost | Landing page sign-in, organization, confirm and activation, sign-in with Microsoft, two services sending: 9 recipients, 5 included, 8 PAU; with the fee 2,908 PAU sent for the day. Portal in English and Italian. |
| Cancel the same day | 2 recipients within the included quantity: 2,900 PAU sent (run twice). |
| Suspend, reinstate | 2 recipients accepted before the suspension and reported after it: accepted late; sending refused while suspended; after reinstatement 12 PAU sent, 4 of them late. |
| Cancel then report | Within the window: billed (10 PAU, 6 late). After the window (control): refused by the hub, shown as not billed, only the earlier 2 PAU sent. |
| Limits and pause | Over the hourly limit (`429`), operator pause and automatic pause (`403 sending_paused`): what the platform refuses is neither delivered nor counted. The automatic pause came after the relay permanently refused 6 of 27 recipients; those 6 had been accepted and stay billed. |
| Reconciliation | Six usage events at the Microsoft emulator, each with the quantity, instant, dimension and plan the hub says it sent. Platform and hub counted the same recipients, except the one of the control. |
| Found and fixed | (1) The hub answers `billed: false` for every suspended or cancelled subscription; the portal told a paying customer "Test or trial: this fee is not charged". The value is now taken only while the hub says `Subscribed`. (2) After a cancellation the portal showed "Charged so far in this period: 0 PAU" for good while the hub had charged 2,900: not shown once cancelled. The stand-in hub now answers `billed` as the real one. |
| Red, then green | 2 backend cases and 1 browser test failed before the fixes, and the stand-in test. After: 131 Marketplace backend tests, 286 browser tests, 8 development-server tests, 70 `tools/e2e` tests, type check, Release build without warnings. Full backend suite, `run-portal-e2e.sh` and CI not run. |
| Seen in the hub (not changed) | The license page shows "Billable PAU 0, 0.00 EUR" for a plan with a bundle. `billed` is not described in its contract. A subscription with no day rated yet is rated only from the day before the run: 22 recipients (44 PAU) moved three days back in the private database, with the rated mark cleared, were not sent. The code says this is intended; section 6 of the contract says the first run sends what was accumulated, and the manual run accepts only the previous day. |
| Left as is | Once cancelled, included/used figures stay at the last status read and the days are read once a day. A consumption-only plan shows "Monthly fee: 0 PAU". |
| Screenshots | `/root/.cache/rystem-screens/mkt-e2e-*`. |
| Not covered | Real Partner Center offer, Fulfillment and Metering APIs, Entra ID, public webhook delivery, natural day and month rollover, the 4 hour window, SMTP submission (mail hosts not started). |

CI for `a53528e` on tag `test-20261227-hubtrial`: `CI` 52068119977, `Frontend CI` 52068120061 and `Azure Terraform validation` 52068119976 passed.

## Second rehearsal with the Licensing Hub and display fixes (013), 2026-12-27

| Item | Value |
|---|---|
| Revision | Platform `93fb16f` (schema 73) for the rehearsal. Licensing Hub `feat/marketplace-saas-metering` `a5c2108` merged with `fix/e2e-portal-navigation` `7788b70` in a private clone. The display fixes below are on `93fb16f`. |
| Setup | As the first rehearsal, both stacks on Docker with Microsoft and Entra emulated and no route out. Scripts in `/root/.cache/mkt-rehearsal/`. |
| Results | PAU sent for the day: purchase with 9 recipients and 5 included 2,908; cancel the same day 2,902; suspend and reinstate 2,916 (8 late); cancel and report within the window 2,902, after it 2,900; right after activation 2,904; trial then renewal 2,906, nothing for the trial day. Emulator totals equal the hub's usage events for 11 subscriptions. Hub end-to-end tests 168/168. |
| Hub defect found | Changing from the plan with a fee to the consumption plan on the day the month is charged loses the fee (16 PAU sent instead of 2,916). Sent to the Licensing Hub to fix. |
| Plan without a bundle | Reports get `404 subscription_not_found`, are kept and retried, and are accepted once the plan has a bundle again. Every plan must have a bundle. |
| Platform defects found and fixed | Old fee and quantities stayed after `license_not_found`; stale used and remaining quantities after a cancellation; "not yet rated" on a report that is never billed. |
| Red, then green | 4 browser tests failed before the fixes. After: 289 browser tests, type check, web build. Backend not changed and not run. |
| Left as is | The operator page does not mark free trials and the cost of a trial day is shown without a "not billed" mark: no free trial is offered for now. |
| Screenshots | `/root/.cache/rystem-screens/mkt-e2e2-*`. |
| Not covered | Real Microsoft, Entra ID or Azure; the emulator accepts any usage event. A real midnight or month rollover, a second subscription month, the 4 hour window, fees charged by day, seat changes, lost webhooks. |

CI for `44a0227` on tag `test-20261227-hubfinal`: `CI` 52104386181, `Frontend CI` 52104386149 and `Azure Terraform validation` 52104386173 passed.

## Final check of the Licensing Hub branch before publishing (013), 2026-12-27

| Item | Value |
|---|---|
| Revision | Platform `75d0249` (schema 73). Licensing Hub `feat/marketplace-saas-metering` `7db5792` merged with `fix/e2e-portal-navigation` `7788b70` in a private clone; upgrade from production `main` `14e6cf5`. |
| Plan changes | PAU sent for the day: fee plan to consumption on the purchase day 2,916; consumption to fee plan 2,916; change right after activation 2,918; there and back the same day 2,914 (fee once); then cancel 2,912. Regression: purchase 2,908, cancel 2,902. Buyer license page matches; hub, emulator and platform reconcile for 8 subscriptions. |
| Upgrade | 7 subscriptions seeded on `main`, then the merged build on the same volume: migrations 79 to 85 without errors, no existing figure changed, nothing billed twice. A subscription suspended during the upgrade had 10 PAU of that day held and sent on reinstatement (`main` would not have billed them). |
| Hub end-to-end tests | 168/168. |
| Display | A plan without a fee no longer says how a fee is charged (`013-AC-29`): 1 browser test red, then 290 passed, type check, web build. |
| Not covered | Real Microsoft, Entra ID or Azure; a real midnight or month rollover; a second subscription month; fees charged on the 1st; operator correction; trial ended by a plan change; bundle taken on the cancellation day. The upgrade used a small data set. |

CI for `db50045` on tag `test-20261227-hubfinal-2`: `CI` 52111863830, `Frontend CI` 52111863786 and `Azure Terraform validation` 52111863850 passed.

## Licensing Hub published for the Marketplace integration (013), 2026-12-27

| Item | Value |
|---|---|
| Revision | Licensing Hub `main` `bae8bb4`, version 0.1.54: `7db5792` and `7788b70` merged; only release notes and `version.json` differ from the tree that was rehearsed. |
| Publication | Authorised by the owner. `Deploy Code` run 52117838980 passed. Before the push, on the merged tree (reported by the hub session): 1163 .NET tests with PostgreSQL, Playwright 139/139, web build. |
| Production, read only | API and site report 0.1.54 `bae8bb4`, `/health` is `Healthy`. Reported by the hub session: six migrations applied (14:15:49 to 14:15:55 UTC), no errors after the restart, billing job off. |
| Recovery | Automatic database backups on, 7 days, one region (reported by the hub session). Point to restore to if needed: just before 2026-12-27 14:15:49 UTC. No restore was tried. |
| Not done | Billing job off; infrastructure not deployed, so its alerts do not exist yet; no product, offer, bundle, plan or webhook registered. |
| Not covered | Portal sign-in with real users, calls with a real API key, real Marketplace flows, production data and amounts. |

## Spam complaints from provider feedback loops (002, 004, 015, #296), 2026-12-27

| Item | Value |
|---|---|
| Revision | Three commits on `28ff897` (schema 73) plus the commit of this record, not pushed. Adds schema 74. |
| Built | ARF reports at `fbl@<bounce host>` and on return-path addresses, believed only with a DKIM signature of a provider the operator lists; suppression the organization cannot release, `email.complained`, a complaint threshold of the automatic pause; portal in English and Italian ([ADR 0279](../adr/0279-spam-complaints.md), [operator guide](../docs/spam-complaints.md)). |
| Red | Portal: the new browser tests were written before the screens and run against the previous screens afterwards, in a copy: 7 failed. One backend case (no attempt number on a complaint that names nobody) failed before its fix. No red run was recorded for the other backend tests. |
| Checked after the code | The code was broken on purpose three times, over the 33 complaint and signature tests: allow list not checked (2 failed), no suppression (7), no count toward the pause (8). |
| Found by the tests | Running the schema 73 script again over schema 74 failed on the widened result of the pause announcement: 73 now drops that function first. |
| Green, backend | `dotnet test Rystem.CommunicationServices.slnx -c Release -m:1`, PostgreSQL 17.10 (Alpine, `max_locks_per_transaction=256`): Applications 2103 passed and 2 skipped, Domains 1382, MailHost 571. |
| Frontend | Type check, build, 296 browser tests, 8 development-server tests. |
| Tools | `tools/azure` 131 (Helm on `PATH`), `tools/e2e` 70. No chart, installer or Terraform change. |
| Test data | Every report and signature was made by the tests. |
| Not tried | Any real provider report or enrollment, `run-portal-e2e.sh` and the compose smoke scripts, Terraform tests, upgrade of a real database, any deployment, load, independent review, CI. |

## Content filtering of outgoing mail (015, ADR 0280, #296), 2026-12-27

| Item | Value |
|---|---|
| Revision | Three commits on `3810a15` (schema 74) plus the commit of this record, not pushed. Adds schema 75. |
| Built | A content filter port with rspamd 4.3.4 as adapter, asked before acceptance by the public API, both portal tests and SMTP submission; refusals counted per organization and shown to the operator in English and Italian; an image with our settings, an optional chart component, installer settings (on by default) and the counter in the reviewed metrics collector ([ADR 0280](../adr/0280-content-filtering-of-outgoing-mail.md), [operator guide](../docs/content-filtering.md)). |
| Red | Before the code: API and portal 12 of 71 failed; SMTP 8 of 9; schema 6 of 12; adapter tests did not compile; metrics exporter 1 of 14; OpenAPI contract 1 of 4; browser tests 5 of 72; chart 54 of 54 (the schema refused the new image); installer 11 failures and 6 errors of 42; the collector test did not import. No red run for the CI step. |
| Real rspamd | Image built from the committed files, run read-only without capabilities. The GTUBE string is rejected (score 15); ordinary mail written by the platform scored 1.2, a hand-written message without `Message-ID` and date and with a capital subject 8.35. 85 to 101 MiB of memory, a 14 MB message handled. No body, subject, address or link of the test messages in the log. The chart's rendered `override.d` files pass `rspamadm configtest` and change the score; an operator's list of linked domains rejects a listed link; an operator's DNS list is queried. |
| Real collector | `otelcol-contrib` 0.160.0 accepts the configuration and keeps the new counter with `outcome` only (synthetic data point). |
| Green, backend | `dotnet test Rystem.CommunicationServices.slnx -c Release -m:1`, PostgreSQL 17 (Alpine, `max_locks_per_transaction=256`): Applications 2137 passed, 1 failed and 2 skipped, Domains 1382, MailHost 580. The failure was a test whose grant list missed the two new functions; after the fix the build had no warnings and that class with the filter tests passed 23 of 23, including the one against the real rspamd. The whole suite was not run again after that one test line. |
| Frontend | Type check, build, 300 browser tests, 8 development-server tests. |
| Tools | `tools/azure` 145 (Helm on `PATH`), `tools/containers` 69 with 10 skipped, OpenAPI validator. |
| End to end | `tools/e2e/run-portal-e2e.sh` on the committed code: 14 passed. That stack runs no content filter. |
| Test data | Synthetic messages only; nothing was sent and no external list was queried. |
| Not tried | Any AKS or other cluster (network policies are only rendered), `az acr build`, an upgrade of a real database, load and memory under load, any external blocklist, false-positive rate on real mail, Terraform tests (no Terraform change), compose smoke scripts, independent review, CI. |

CI for `3810a15` (spam complaint ingestion) on tag `test-20261227-complaints-2`: `Frontend CI` 52144901804 and `Azure Terraform validation` 52144901859 passed; `CI` 52144901833 passed on a rerun of `container-packaging`, whose admin edge smoke had failed once without a message and passes locally.

## Complaint ingestion after the security review (002, 004, 008, 015, #296), 2026-12-27

| Item | Value |
|---|---|
| Revision | Two commits on `9cdb4d5` (schema 75) plus the commit of this record, not pushed. No new schema version: 074 corrected in place, since no deployment has it and 075 redefines none of the changed objects. A database already migrated with the earlier 074 has to be recreated. |
| Found by | An independent security review of the ingestion recorded above: seven defects. |
| Built | A report counts only when its signed `To` is `fbl@<bounce host>` or a report address the operator lists (new list, portal in English and Italian); identifiers come from signed content only, never from the delivery address; SMTP submission replaces a `Message-ID` of the platform's form; an ambiguous reported author is refused; a named recipient is never replaced by another; complaints count only for mail answered since they are counted; a report that could count and cannot be checked for lack of a resolver is answered `451` ([ADR 0279](../adr/0279-spam-complaints.md), [operator guide](../docs/spam-complaints.md)). |
| Red | Before the fixes, with only empty members added so that the tests compile: 11 of 149 selected `Domains.Tests` failed, 36 of 92 selected `Applications.Tests`, 2 of 3 browser tests of the panel. Each finding had failing tests. The upgrade test first failed on its own test data; corrected, it failed on the finding, a complaint counted against no answered recipient. |
| Green, backend | `dotnet test Rystem.CommunicationServices.slnx -c Release -m:1`, the whole suite on the final code, no build warnings: Applications 2177 passed and 2 skipped, Domains 1402, MailHost 580. |
| Database used | PostgreSQL 17 (Alpine), `max_locks_per_transaction=256`, and `fsync=off`, `full_page_writes=off`, `max_wal_size=4GB`, `checkpoint_timeout=30min`. With the default settings a 256 s checkpoint on this disk had made the `DROP DATABASE` of `DeploymentRoleProvisioningTests` pass its 30 s command timeout in a partial run. |
| Frontend | Type check, build, 301 browser tests, 8 development-server tests. |
| Tools | `tools/azure` 145 (Helm on `PATH`), `tools/e2e` 70, `tools/containers` 69 with 10 skipped, `run-admin-edge-smoke.sh`. No new route, chart or installer change. |
| End to end | `tools/e2e/run-portal-e2e.sh` on the code committed: 14 passed. Those journeys do not include complaints. |
| Test data | Every report and signature was made by the tests. |
| Not tried | Any real provider report or enrollment, including the redirect through a mailbox; upgrade of a real database; Terraform tests and the other compose smoke scripts (nothing of theirs changed); any deployment; load; CI; a second review. |

CI for `8ea30a5` (content check of outgoing mail) on tag `test-20261227-content`: `CI` 52152069230, `Frontend CI` 52152069241 and `Azure Terraform validation` 52152069363 passed.

## Content check after the review (015, ADR 0280, #296), 2026-12-27

| Item | Value |
|---|---|
| Revision | Commits on `f584a69` (schema 75), not pushed. No new schema version: 075 corrected in place, since no deployment has it. A database already migrated with the earlier 075 has to be recreated. |
| Found by | An independent review of the content check recorded above, with the real image: large or slow messages accepted unjudged, a reply over 1 MiB taken for no answer, links and parts rspamd leaves unread, the sender's name not judged, no way to authenticate to an rspamd elsewhere, and three smaller points. |
| Built | Mail passes unjudged only when rspamd cannot be reached; a timeout, a dropped connection or no free place refuses temporarily; 8 checks per process and 2 per organization; rspamd may use 1,536 MiB; unchecked acceptances are counted per organization and shown to the operator. The reply is read up to its action. rspamd refuses more than 100,000 different links by a rule of the image and waits 20 s for its checks; the platform refuses more than 500 parts, 16 levels or 100,000 link occurrences before asking. The sender's name is judged and only that name is queued. A secret header from a Kubernetes Secret (chart and installer). Timeout at most 15 s; pause and limits checked before judging ([ADR 0280](../adr/0280-content-filtering-of-outgoing-mail.md), [operator guide](../docs/content-filtering.md)). |
| Found while fixing | Counting parts with a general parser took 5.5 to 6.4 s and over 3 GB in the accepting pod for 10 MiB of tiny parts (1,048,564 of them): the bounded scan of inbound mail now comes first. An rspamd rule was needed because it reads links the platform cannot (relative ones, IP numbers, attachments it takes for HTML). A failed acceptance of unchecked SMTP mail kept its database connection. |
| Red | Before each fix: adapter tests 37 of 63 failed; API and portal 22 of 82; SMTP 6 of 12; tools/azure 8 failures and 3 errors of 150; rspamd image settings 2 of 2; real rspamd with the earlier image 3 of 7, then 1 of 2 for the link rule; IP forms of links 3 of 76; reading past the limit 2 of 2; kept connection 1 of 1; browser 1 of 12. |
| Real rspamd | Image built from the committed files, read-only without capabilities. A listed domain is rejected after 1,300 and 30,000 links, beside 5,000 long links (reply over 1 MiB), as the 500th part and 16 levels down; a check that takes 9 s is waited for; 101,000 relative links are rejected and 99,000 accepted. CI mounts the test list and rule (`tests/rspamd`). |
| Measured before | Earlier image at 512 MiB: 10 MiB of `a.co ` took 505 MiB and 2.1 s; four at once, both workers killed. |
| Measured after | Final image at 1,536 MiB, messages within the platform's limits (10 MiB of short lines, of 100,000 links, of 500 parts, a 7 MiB attachment): one at most 195 MiB and 0.7 s; up to 48 at once at most 660 MiB, none killed, up to 13 s, so some are refused temporarily after 5 s. Asked directly, past the platform's counter: four of 10 MiB of different links at most 400 MiB; eight of a repeated link the counter does not see 750 MiB; eight of `a.co ` repeated 2.1 million times are killed, which is why the platform counts occurrences. |
| Green, backend | `dotnet test Rystem.CommunicationServices.slnx -c Release -m:1`, the whole suite on the final code, with `TEST_RSPAMD` and `TEST_RSPAMD_LISTS` set to the image above, no build warnings: Applications 2245 passed and 2 skipped, Domains 1402, MailHost 584. PostgreSQL 17 (Alpine) with the settings of the entry below. |
| Frontend | Type check, build, 302 browser tests, 8 development-server tests. |
| Tools | `tools/azure` 150 (Helm on `PATH`), `tools/containers` 71 with 10 skipped, `tools/e2e` 70, OpenAPI validator, `run-admin-edge-smoke.sh`. No new route. |
| End to end | `tools/e2e/run-portal-e2e.sh`: 14 passed. That stack runs no content filter. |
| Test data | Synthetic messages only; nothing was sent and no external list was queried. |
| Not tried | Any AKS or other cluster (network policies and Secrets only rendered), an rspamd at a public address, `az acr build`, an upgrade of a real database, sustained load, false-positive rate on real mail, Terraform tests (no Terraform change), the other compose smoke scripts, a second review, CI. |

CI for `04cdba2` (complaint ingestion fixes) on tag `test-20261227-complaint-fixes`: `CI` 52161828063, `Frontend CI` 52161827992 and `Azure Terraform validation` 52161828118 passed.

## Signed webhooks (003 phases 4–9, ADR 0281, #286), 2026-12-27 and 28

| Item | Value |
|---|---|
| Revision | Commits `0846b45` (phase 4) to the commit of this record, on `63c3e54` (schema 75), not pushed. Adds schema 76. |
| Built | Signed requests (Standard Webhooks `v1`) to public HTTPS addresses only; webhooks of an organization with one-time secrets, rotation overlap and audit; a restricted dispatcher (profile `Webhooks`) with retries, fairness and automatic disable; delivery history, resend and replay; portal page in English and Italian; chart, Terraform, installer and local stack; verification script and guide ([ADR 0281](../adr/0281-signed-webhooks.md), [guide](../docs/webhooks.md)). |
| Red | Before the code: phase 4, both test projects did not compile (`WebhookSignature`, `WebhookUrlRules`, `WebhookTestPayload`, `SafeWebhookClient`, `WebhookSecretContext` missing); phases 5–7, `Applications.Tests` did not compile (stores and dispatch service missing); browser tests 9 of 10 failed; Terraform 2 failed, 5 passed, 3 skipped; chart and secret seeding 8 failures and 1 error of 69; installer 3 failures and 1 error of 49; admin edge routes 10 failures; collector 2 of 8; local stack 2 failures and 3 errors of 71; lab receiver and verification script did not import. |
| Not red first | The test that the worker logs and counts nothing private (it checks what was already built), the end-to-end journey and the added edge probes. |
| Found while testing | The first whole run failed 740 `Applications.Tests`: two fixtures granted the tenant role without the new functions and the run then ran out of connections. The first whole end-to-end run failed the mail journey (12 passed, the journeys after it not run): the added service took an address the `sender` service is given; the stack now chooses addresses from a range of their own, with a test that failed before. |
| Backend | At `5036d4a`, `dotnet test Rystem.CommunicationServices.slnx -c Release -m:1`, PostgreSQL 17 on tmpfs, `max_locks_per_transaction=256`: `Domains.Tests` 1463 passed; `MailHost.Tests` 584 passed; `Applications.Tests` 2339 passed, 2 skipped, **1 failed**. No rspamd ran here. |
| The failure | `MarketplaceCycleTests.When_the_oldest_usage_is_refused_what_came_after_it_is_set_aside_without_more_calls` (#295, not changed here): 5 hub calls instead of 4. It records usage 9 to 16 minutes in the past and reports are grouped by UTC day; this run reached it just after midnight. The 65 tests of the class passed at 00:36 UTC, and moving the usage of that test across midnight reproduces a failure (6 calls). The test is not fixed. |
| Frontend | At `5036d4a`: `npm run typecheck`, `npm run build` and `npm test`, 312 passed. |
| Tools | `tools/azure` 158 (Helm on `PATH`), `helm lint`, `tools/containers` 73 with 10 skipped, `tools/e2e` 76, `tools/webhooks` 7, Terraform AKS tests 10 of 10, `run-admin-edge-smoke.sh`. |
| End to end | At the same code, `tools/e2e/run-portal-e2e.sh`: 15 of 15 journeys passed (4.7 minutes). The webhook journey uses the real portal and dispatcher and a lab application that checks every request with `tools/webhooks/verify-signature.py`: add, a refused private address, activation by test, a relayed message, a `500` followed by the retry, resend and delete. |
| Test data | Synthetic only; every receiver was on this machine. |
| Not tried | Any public receiver (T034), deployed egress rules (T035), key custody, rotation, backup or restore (T036); any AKS or other cluster (chart only rendered); `az acr build`; an upgrade of a real database; load; the other compose smoke scripts; independent review; CI, including its new verification step. |

## Signed webhooks after the independent review (003, ADR 0281, #286), 2026-12-28

| Item | Value |
|---|---|
| Revision | Commits `2e94c1b` to `b5d1b32` and the commit of this record, on `5392d7f`, not pushed. Migration 076 is changed in place: the platform has not been deployed anywhere. |
| Fixed | A backlog of failing webhooks slowed every organization; a suspended organization was still sent to; replay, disable and enable could grow the database without limit, and retention removed 10,000 deliveries a run; a status below 100 broke the check constraint and was resent every minute; Azure's `168.63.129.16` was reachable; the installation's own public names and addresses were reachable; cluster and local names were resolved; the limit of 10 actions a minute was reset by recreating a webhook; a full-width delimiter in a host threw; ADR 0281 did not say that the sender pod also holds `rystem_auth` and `rystem_tenant` (T041 stays open). |
| Red | Each on the code before its fix. Claim 4,483 pages and backlog count 2,989 pages on a large backlog; a backlog of 7 instead of 1 with an organization suspended, its deliveries counted; statuses `99` and `7` recorded and the constraint violated; `168.63.129.16` accepted by the address policy and absent from both network policy tests; internal names accepted and resolved; 5 full-width hosts threw `UriFormatException`; refused destinations 13 backend tests against a stub, chart and installer 3 failures and 1 error, Terraform output missing; limits and replay 7 backend tests (40,000 rows left after four replays and disables, 15,000 of 25,000 old deliveries left after a run) and 1 browser test. |
| Not red first | The tests that an empty list of refused destinations refuses nothing. A first version of the status test passed without a fix, because Kestrel does not write a status under 100; the receiver now writes the bytes itself. |
| Flaky test | `MarketplaceCycleTests.When_the_oldest_usage_is_refused_…` failed from about 00:09 to 00:16 UTC: its usage fell on two days. Reproduced by moving its usage across midnight (6 calls instead of 4). The tests of late usage now count from one instant that keeps them on one UTC day; the 65 tests of the class passed with that instant at the end of yesterday and at 31 minutes ago. Only the test was wrong: billing by UTC day is intended and the amounts set aside were right; near midnight the hub is asked about each day, one or two calls more. |
| Measured | 5 failing webhooks with 200,000 waiting retries each and 1 healthy one, 10 seconds: 160 deliveries before and 5,400 after (about 5,400 to 6,000 without a backlog), claim median 275.6 ms and 3.5 ms, backlog count 146 ms and 3.6 ms. One run of retention removed 200,000 deliveries with their attempts in 1.7 s. A replay of 10,000 events took 0.1 to 0.6 s on a settled table; turning the webhook off then left no replayed row. 5,000 idle webhooks of 1,000 organizations: claim median 2.7 ms, backlog count 16 ms. |
| Backend | At `b5d1b32`, `dotnet test Rystem.CommunicationServices.slnx -c Release -m:1`, PostgreSQL 17 on tmpfs, `max_locks_per_transaction=256`, `max_connections=100` as in CI: `Domains.Tests` 1484 passed; `MailHost.Tests` 584 passed; `Applications.Tests` 2378 passed, 2 skipped, **2 failed**. `Applications.Tests` again: 2379 passed, 2 skipped, **1 failed**. |
| The failures | First run: `SenderAlignmentTests` found no free connection, and `DnsRecordsHttpTests` found its UDP port taken. Second run: `SendingLimitTests.Concurrent_acceptances_never_exceed_the_allowance`, which starts 30 acceptances at once, found no free connection. None of the three was changed; their three classes then passed alone (37 tests), and every test passed in one of the two runs. Sampled every 3 s in the second run: at most 59 connections, falling back to 1–3; no webhook statement among them. The machine was loaded by other work (load average 14 to 25 on 16 cores). No clean whole run was obtained. |
| Frontend | `npm run typecheck`, `npm run build` and `npm test`, 313 passed. |
| Tools | `tools/azure` 160, `helm lint`, `tools/containers` 73 with 10 skipped, `tools/e2e` 76, `tools/webhooks` 7, Terraform AKS tests 10 of 10, `run-admin-edge-smoke.sh`. |
| End to end | `tools/e2e/run-portal-e2e.sh`. First run: 6 passed, **1 failed**, 8 not run: the portal's test message could not be signed (DKIM not ready) on its first attempt and the retry came after the journey's 60 s wait. Second run: 15 of 15 passed (6.8 minutes). |
| Not tried | As above: no public receiver, deployed egress rules, key custody or rotation, cluster, upgrade of a real database, other compose smoke scripts, new independent review or CI. |

CI for `5392d7f` (signed webhooks) on tag `test-20261228-webhooks`: `Frontend CI` 52196576784 and `Azure Terraform validation` 52196576781 passed; `CI` 52196576799 passed on a rerun of two jobs that had failed once (a test runner crash after a passing test in the Postfix lab, and the DNS publication journey).

## Attachments on the send API (001 US-001-02 and US-001-04, ADR 0282, #282), 2026-12-28

| Item | Value |
|---|---|
| Revision | Commits `3cc9dd8` to the commit of this record, on `c865754` (schema 76), not pushed. Adds schemas 77 to 79. |
| Built | Tenant attachment and scan policy (API, portal in English and Italian); staged upload with restricted roles and cleanup; send with up to 20 files and 50 MiB, fingerprint v3; composing, signing and sending through a private encrypted spool; public edge route; Azure chart, Terraform and installer; Compose files; S3-compatible content store ([ADR 0282](../adr/0282-attachments.md), [API](../docs/public-email-api.md#attachments), [storage](../docs/content-storage.md), [scanning](../docs/malware-scanning.md)). |
| Red | Each before the code: domain rules 9 failures; policy 3 HTTP and 6 browser tests; upload 10; large-message pipeline 6 and 24; send 17 of 17 and 1 browser test; edge route `413`; refusal while a client is still sending, seen over a real socket; chart 9, Terraform, installer 4 and 2; Compose check; the scanner stand-in of the local stack did not import; end-to-end journey "Attachments are switched off"; S3 store 18 of 18; edge route contract 2 errors on the new routes; the dkimpy check had no message to read. |
| Not red first | The case of a spool that cannot be written (the behaviour existed: the test failed only after removing the catch it relies on), the scanner lab against the platform's image, the content store lab and the restore journey (they check what was already built). |
| Memory (001-SC-006) | A message of 71,749,265 bytes (20 files, 52,428,800 bytes, all scanned at dispatch) added at most 199,680 bytes of live managed memory while dispatched. With a deliberately buffered copy the test measured 71,899,024 bytes and failed. Bound: 64 MiB. |
| Independent signature check | `dkimpy` 1.1.8 verified that message and refused it after changing one character of a file; the end-to-end journeys verify delivered messages with it too. |
| Real content filter | `rspamd` built from `deploy/rspamd`: `RspamdContentFilterTests` 80 of 80, attachment names and types included. |
| Content store lab | `tools/content/run-object-store-lab.sh`, SeaweedFS (S3) and Azurite 3.38.0 (Blob) over TLS: 4 of 4. |
| Scanner lab | `tools/content/run-clamav-lab.sh`, ClamAV 1.5.5, signatures 28210: 17 of 17 with the platform's limits. With the defaults of the upstream image 2 failed: an archive unpacking past the limit and a stream above the platform's limit were reported **clean**. The Compose scanner service started healthy on an isolated network (949 MiB). |
| Restore rehearsal | `src/frontend/e2e/restore.spec.ts`: database and `Local` content folder dumped, destroyed and restored with the same keys; a message with a file queued before was delivered once, intact and signed. |
| End to end | `tools/e2e/run-portal-e2e.sh`, journeys of `9c66bbb`, started just before `9df2ac4` wrote the same three upload routes out as literals: 17 of 17 passed (7.5 minutes). |
| Frontend | `npm run typecheck`, `npm run test:dev` (8), `npm run build` and `npm test`, 320 passed. |
| Tools | `tools/azure` 170 (Helm on `PATH`), `tools/containers` 74 with 10 skipped, `tools/e2e` 80, `tools/backup` 2, `tools/smtp` 6, `tools/webhooks` 7, `tools/dnssec` 11, `tools/openapi/validate.sh`, Terraform AKS tests 11 of 11. |
| Packaging | `run-smoke.sh`, `run-edge-smoke.sh`, `run-admin-edge-smoke.sh` and `run-user-edge-smoke.sh` passed. `check-compose.sh` fails on this machine before and after this work (Compose 2.40.3 omits `create_host_path: false`); a temporary copy reading the missing value as false passed. |
| SMTP labs | `run-tls-lab.sh` (11 tests, 10 wires verified with `dkimpy`), `run-postfix-lab.sh` and `run-mailpit-lab.sh` passed from temporary copies that trust the lab certificate through `SSL_CERT_FILE` instead of the host's store, with `dkimpy` in the verifier container. |
| Backend | `dotnet test Rystem.CommunicationServices.slnx -c Release -m:1`, PostgreSQL 17 on tmpfs, `max_locks_per_transaction=256`, `max_connections=200`, with `rspamd` and DKIM fixtures (then `verify-fixtures.py --attachments` passed): `Domains.Tests` 1493 passed; `MailHost.Tests` 584 passed; `Applications.Tests` 2474 passed, 2 skipped, **1 failed**. |
| The failures | Two whole runs, one failure each; every test passed in one of the two. First: the restore verifier did not find the .NET runtime (exit 131), because the test strips `DOTNET_*`; the second run points `RESTORE_VERIFY_APPHOST` at a wrapper that sets `DOTNET_ROOT`. Second: `DnsLookupTests.No_answer_in_time_is_unavailable` found the UDP port of its loopback resolver taken (`LoopbackDns`, not changed here); the 32 tests of the class then passed alone. No clean whole run was obtained. |
| Test data | Synthetic only. No real relay, mail provider or cloud service. |
| Not tried | Azure Blob Storage, Amazon S3 or another real object store (T110); signature updates, stale signatures and many scans at once (T111); large messages through a real relay (T112); a real backup and restore (T113); load (T114); any AKS or other cluster (chart only rendered and tested); the Compose scanner overlay together with the application; upgrade of a real database; `az acr build`; the DNSSEC and DSN collector labs (not affected); independent review; CI. |

CI for `5927f5c` (webhook review fixes) on tag `test-20261228-webhook-fixes`: `CI` 52220762268, `Frontend CI` 52220762078 and `Azure Terraform validation` 52220762106 passed.

## Attachments after the independent security review (001, ADR 0282, #282), 2026-12-28

| Item | Value |
|---|---|
| Revision | Commits `c2cca9a` to the commit of this record, on `52df153`, not pushed or tagged. Schemas 77 to 79 corrected in place: nothing is deployed. |
| Built | The nine findings of the review and one of the client SDK review; per finding in [ADR 0282](../adr/0282-attachments.md#after-the-independent-security-review). |
| Red, then green | 1 (file deleted after a lost completion answer): `RetryRecorded` instead of accepted, and the object deleted with the database gone. 2 (upload places): a third upload of a key answered 201, a trickling client was still being received after 10 s, a silent one got 400 once the Kestrel rate was off, unit tests did not compile. 3 (one slow relay): state not reached in 40 s, and 6 option cases. 4 (infected turned clean): `sent` instead of `attachment_rejected`, `clean` instead of `infected`. 5 (old workers): the claim of the release before took a message with a file. 6 (Azure failures): `AggregateException` escaped. 7 (leftover files): the old temporary file stayed, in both cleanups. 8 (spool): a message was sent with the spool full, three sizes too small were accepted, two reservations did not wait, a spool counted on more than its file system holds, 2 chart tests. 9 (key share): 201 instead of `storage_capacity_exceeded`, 2 of 2. `Retry-After`: the edge smoke, for an upstream 429 without the header, for the edge's rate limit and for its connection limit. |
| Not red first | The application already sent `Retry-After` on every 429 and 503 of an upload: its test passed as written. The check that the reserved room holds a message written and signed is a guard of the estimate, not of a finding. |
| Backend | `dotnet test Rystem.CommunicationServices.slnx -c Release -m:1` at `1c9be6c`, PostgreSQL 17 on tmpfs, `max_locks_per_transaction=256`, `max_connections=200`, with `rspamd` built from `deploy/rspamd` and DKIM fixtures: one whole clean run, `Applications.Tests` 2507 passed and 2 skipped, `Domains.Tests` 1493, `MailHost.Tests` 587, no failures. |
| Independent signature check | `verify-fixtures.py --attachments` on the fixtures of that run, in the verify image without network: passed, the message of 71,749,265 bytes included. |
| Content store lab | `tools/content/run-object-store-lab.sh`, SeaweedFS (S3) and Azurite (Blob) over TLS: 4 of 4. |
| Tools | `tools/azure` 170 (Helm on `PATH`), `tools/containers` 74 with 10 skipped, `tools/openapi/validate.sh`, `run-edge-smoke.sh` passed. |
| End to end | `tools/e2e/run-portal-e2e.sh` on the same code: 17 of 17 passed (7.9 minutes). |
| Not run | Frontend typecheck, build and unit tests (no frontend file changed), the SMTP, scanner and Terraform labs and the other smoke scripts (nothing of theirs changed); CI (not pushed); no independent review of these fixes. |

CI for `52df153` (attachments) on tag `test-20261228-attachments`: `CI` 52257343141, `Frontend CI` 52257343196 and `Azure Terraform validation` 52257343039 passed.

## Delivery review fixes (002, ADR 0261 and 0282, #282), 2026-12-28

| Item | Value |
|---|---|
| Revision | Commits `d39dae7` to the commit of this record, on `93f6efa`, not pushed. No schema change. |
| Claim race | A claim's row larger than PostgreSQL's output buffer reached the client before the commit; the options and attachments read on a second connection came back empty and the message was failed for good. Now the claim is read and closed first, and a message that cannot be put together is never failed ([ADR 0261](../adr/0261-relay-delivery-units.md)). |
| Red, then green | With a deferred trigger sleeping at the claim's commit: a large message with unsubscribe, a large message with a file, and two cases of a message that cannot be put together, 4 of 5 failed before the fix (the fifth, a claim whose commit fails gives nothing, already held). |
| Same pattern elsewhere | All 143 data reader scopes and 125 transaction scopes of `src/backend` scanned for work done before the statement or transaction ends (webhooks, marketplace usage, inbound, submission, uploads, outbox, events, DNS, mail store), the reported lines read: only the delivery claim had it. |
| Memory of 8 stored messages | Test harness with the real reader, signer and MailKit transport against a local peer, not the pod: 32 messages of 10 MiB, 8 at once, all accepted; peak working set 690 MiB with a 576 MiB heap limit and 989 MiB without one, about 350 and 600 MiB above the start. The idle application container of the local stack (portal, API and dispatcher together) used 70 to 171 MiB. Dispatcher limit 768 MiB → 1536 MiB (chart test red first). |
| Waiting | Red first: a unit short of time in its claim was sent; a unit behind the signer was recorded `signing_unavailable` after 31 s; after a stop began 2 messages left from the application and 3 from the delivery host instead of 1; the claim lease the service counts on. |
| Backend | `dotnet test`, Release, PostgreSQL 17 on tmpfs, `max_locks_per_transaction=256`, `max_connections=200`, `rspamd` from `deploy/rspamd` and DKIM fixtures. Whole solution at `ac2ecdf`: `Domains.Tests` 1493 passed, `MailHost.Tests` 588, `Applications.Tests` 2517 passed, 2 skipped, 1 failed: a test expected a damaged sender name to fail the message. Its expectation was changed (`2dfadcd`, test and ADR only) and `Applications.Tests` run again whole: 2518 passed, 2 skipped. |
| Independent signature check | `verify-fixtures.py --attachments` on the fixtures of the last run, in the verify image without network: passed, the message of 71,749,265 bytes included. |
| SMTP labs | At `3be2a3c`, from temporary copies trusting the lab certificate through `SSL_CERT_FILE`: `run-tls-lab.sh` (11 tests, 10 wires verified) and `run-postfix-lab.sh` (9 tests) passed. |
| End to end and tools | `tools/e2e/run-portal-e2e.sh` at `2dfadcd`: 17 of 17 passed (7.5 minutes). `tools/azure` 171. |
| Not run | Mailpit, scanner, object store and Terraform labs and the smoke scripts (nothing of theirs changed); CI (not pushed); memory inside a memory-limited cluster; no independent review of these fixes. |

## .NET client SDK (010 US-010-01 to 05, ADR 0293, #293), 2026-12-28

| Item | Value |
|---|---|
| Revision | Commits `774bb5e` to the commit of this record on branch `sdk-work`, made from `52df153` and rebased on `93f6efa` afterwards (the results are of the tree before the rebase), not pushed. No server code and no shared build setting changed: the solution gained the library and its tests, CI one step. |
| Baseline | `dotnet build Rystem.CommunicationServices.slnx -c Release` at `52df153`: 0 warnings, 0 errors. The existing tests were not run. |
| Built | `Rystem.CommunicationServices.Client` 0.1.0 (`net10.0`): send (inline, template, attachments, unsubscribe), status, events, retries, staged upload, read and delete, webhook verification, dependency injection, package with XML documentation, README, placeholder license, symbols and SourceLink ([ADR 0293](../adr/0293-dotnet-client-sdk.md), [guide](../docs/dotnet-sdk.md)). |
| Red | Each before the code: skeleton, missing project and type, then the surface not approved; send and status, types missing, then 2 failed of 91 (an unreadable `200` counted as a refusal, and the surface); retries, 29 failed of 138; package, `README.md is not in the package`; attachments and webhooks, types missing; a handler that rewrites the address taken for a followed redirect, 1 failed; a source failing its own way when the time limit stopped it, reported as its own fault instead of retried, 1 failed. |
| Not red first | Apart from the missing types, the behaviour tests of attachments and webhooks, the contract tests against the host and the memory test passed on their first run. The memory test was then run with each file deliberately buffered: 21,082,960 bytes of live memory, failed. |
| Tests | `dotnet test tests/sdk/Client.Tests -c Release`, PostgreSQL 17 on tmpfs: 202 passed, 1 skipped (the package sample, run by the check below), 0 failed: five runs in a row, then three on two CPUs. One earlier run failed one timing test of the client, whose fake clock drifted when the machine was busy; the clock of those tests now moves only while the client waits. |
| Server contract | Against the real service in process with its restricted database roles: send and refusals, states and failures, the OpenAPI members, codes, enumerations and upload headers, lost answers, throttling, a busy service, uploads, a stand-in virus scanner and content filter. Webhooks against the published vector and the server's signer. |
| Memory (010-SC-004) | 50 MiB in five attachments added 243,464 bytes of live managed memory (bound 16 MiB), measured while a stand-in read the uploads. |
| Package (010-SC-006) | `bash tools/sdk/check-package.sh`: pack, contents, repository commit, SourceLink, one dependency; installed from a local feed into a new `net10.0` project, the README sample built and, against the service on Kestrel over TLS, printed the accepted message as `Pending`. The sample process trusted the test certificate through `SSL_CERT_FILE`. |
| Build | `dotnet build Rystem.CommunicationServices.slnx -c Release --no-incremental`: 0 warnings, 0 errors. `tools.azure.test_tag_only_workflows` 3 passed. |
| Not tried | The existing backend, frontend and tool suites; CI (no tag pushed); a deployed service behind its edge, webhooks delivered by it, a real scanner; Windows or macOS; trimming or native compilation of an application; publication to NuGet. |

## .NET client SDK after its independent review (010, ADR 0293, #293), 2026-12-28

| Item | Value |
|---|---|
| Revision | Commits after `e810b3c` up to `7ab7cd3` on branch `sdk-work`, rebased on `93f6efa` afterwards (the results are of the tree before the rebase), not pushed. No server code and no shared build setting changed; the test project gained `Microsoft.Extensions.Http.Resilience` 10.9.0. |
| Fixed | Resilience handlers removed from the client, other pipeline exceptions wrapped with key and doubt, a new source stream for every write; the message read once before the first wait; `GetUploadAsync` and `DeleteUploadAsync` (false for one already cleaned up); at most four upload places per client and a longer wait after the edge's `429`; no redirect with any reachable handler, the `HttpClient` constructor replaced by a handler constructor; a second registration refused; international sender domains in the upload header; no build paths in the package; the statement about doubt reworded; error codes numbered; the webhook sample bounded. |
| Red | Each before the fix: pipeline, 5 failed of 5 (`MayHaveBeenAccepted` false, a raw `TimeoutRejectedException`, "attachment changed"); reused lists, every recipient the next one's; upload names, compile errors; upload places, 10 at once, the queue time test 40 s for 80, a retry after 1 s; redirects, the message reached the other address (and compile errors for the constructor); second registration and international domain, 3 failed; package, "the path of the checkout ... is in the assembly or its symbols"; wording, numbering and sample, 5 failed. With the removal taken out again, the four ways of adding a resilience handler fail; with the shared limit taken out, 10 uploads at once. |
| Tests | `dotnet test tests/sdk/Client.Tests -c Release`, PostgreSQL 17 on tmpfs: 230 passed, 1 skipped (the package sample, run by the check below), 0 failed: five runs in a row, then three on two CPUs. |
| Package | `bash tools/sdk/check-package.sh` at `7ab7cd3`: now runs the documented `dotnet pack` without extra options, checks that neither assembly nor symbols carry the checkout path and that sources are under `/_/`; installed from a local feed, the README sample ran against the service over TLS and printed `Pending`. |
| Build | `dotnet build Rystem.CommunicationServices.slnx -c Release --no-incremental` at `7ab7cd3`: 0 warnings, 0 errors. `tools.azure.test_tag_only_workflows` 3 passed. |
| Open | The server's new upload caps per organization and key (statuses, codes, `Retry-After`) are not followed yet (T027). |
| Not tried | The existing backend, frontend and tool suites; CI; a deployed service or its real edge (the `429` and the four places were simulated); Windows or macOS; .NET Aspire itself (its resilience registration was reproduced); publication. |

## .NET client SDK on the new upload limits (010 T027, ADR 0293, #293, #282), 2026-12-28

| Item | Value |
|---|---|
| Revision | Branch `sdk-work` rebased on `main` at `93f6efa` (one conflict, both sides kept in this file); code `d57197e`, documents `6f2b487`, not pushed. No server code changed. |
| Changed | Codes `upload_concurrency_limit` (34) and `upload_too_slow` (35); at most two uploads and two sends with files at once in a client, a higher `UploadConcurrency` counting as two; a `429` upload refusal without a code or for want of a place waits about 5, 10 and 20 s; `upload_too_slow` and `storage_capacity_exceeded` get one more attempt; an upload's time is computed at 64 KiB a second. |
| Red | The SDK as it was, against the new host: 229 passed, 1 skipped, 1 failed (the contract test, two codes unknown). With the codes only: 8 behaviour tests failed, among them thirty sends at once filling the quota of unused files. |
| Found | Against the service on a real socket, the `408` of a slow file, sent while the file is still arriving with `Connection: close`, mostly does not reach a .NET client: it reports `Error while copying content to a stream` (broken pipe). The client retries it as a broken connection with the same key and bytes, up to `MaxAttempts`; the final error then has no status and no code. Documented; no change in the client can read that answer. |
| Tests | `dotnet test tests/sdk/Client.Tests -c Release`, PostgreSQL 17 on tmpfs: 249 passed, 1 skipped (the package sample, run by the check below), 0 failed: five runs in a row, then three on two CPUs at `6f2b487`. `UploadLimitHostTests` uses the real service: places of a key and of an organization, the quota of unused files, a silent and a trickling file, and a 4 MiB file refused before it is sent. |
| Package | `bash tools/sdk/check-package.sh` at `6f2b487`: passed; the README sample ran against the service over TLS and printed `Pending`. |
| Build | `dotnet build Rystem.CommunicationServices.slnx -c Release --no-incremental` at `6f2b487`: 0 warnings, 0 errors. `tools.azure.test_tag_only_workflows` 3 passed. |
| Not tried | The existing backend, frontend and tool suites; CI; a deployed service or its NGINX edge (its `429` and `503` were simulated, and whether a `408` gets through it is not known); Windows or macOS; .NET Aspire itself; publication. |

CI for `93f6efa` (attachment review fixes) on tag `test-20261228-attachment-fixes`: `CI` 52285573602, `Frontend CI` 52285573682 and `Azure Terraform validation` 52285573751 passed.

CI for `1bd427b` (delivery claim fix and .NET client SDK) on tag `test-20261228-delivery-sdk`: `CI` 52305547527, `Frontend CI` 52305547660 and `Azure Terraform validation` 52305547499 passed.

## MIT license of the .NET client (OQ-028, 010, #293), 2026-12-28

The owner chose MIT for the client library only. `tools/sdk/check-package.sh` failed first with "the MIT license is not declared", then passed, with the README sample run from the local feed, on a local PostgreSQL 17. Nothing was published.

## Admin edge smoke says which expectation failed (#296), 2026-12-28

`CI` 52312041017 (tag `test-20261228-sdk-license`, `3350eb3`) failed in `run-admin-edge-smoke.sh` with no output, as 52144901833 had on its first attempt; `Frontend CI` 52312041027 and `Azure Terraform validation` 52312040997 passed. The script now prints its last steps, with the observed values, and the edge log when an expectation fails (checked with a deliberately wrong expectation). 60 local runs did not reproduce the failure: its cause is still unknown.

## Admin edge smoke and portal journeys on a quicker machine (#296, #286), 2026-12-28

`CI` 52322082321 (tag `test-20261228-edge-diagnostics`, `4b6a918`) failed twice over. The admin edge smoke now said why: `test 429 = 200` among the mailbox routes, so the checks made one at a time were faster than the edge allows a client, which is what the two earlier silent failures probably were too. They now keep below 20 requests a second, and their request budget no longer builds up (peak 0 of a burst of 60 locally); the browsing journey and the flood run as before. The webhook journey of the portal failed once while waiting for the new signing secret, with nothing to say why: `run-portal-e2e.sh` now prints the page snapshot and the service logs when a journey fails, checked with a deliberate failure. **The cause of that journey failure is unknown.**

## Webhook backlog test measured the catalog (003-FR-014, #286), 2026-12-28

`CI` 52330027253 (tag `test-20261228-edge-pace`, `444ac1a`) failed only in `WebhookBacklogTests`: "A claim read 2808 pages (force_generic_plan)"; the edge smoke and the portal journeys passed. Reproduced on PostgreSQL 17.11 with another session creating and dropping tables: 2,850 to 2,870 pages. With `auto_explain`, the statements on the deliveries stayed near 300 pages; the rest was in none of them: the server reading its catalog again to plan. The test now counts the pages of the deliveries and their indexes only (`pg_stat_get_xact_blocks_fetched`), with a bound of 1,000 instead of 2,000: 270 to 311 under that churn; the claim of `5392d7f`, put back for one run, reads 5,169 and fails. The webhook tests passed four times (135 each). The product did not change.

CI for `ca8d4cc` on tag `test-20261228-backlog`: `CI` 52340678863, `Frontend CI` 52340677922 and `Azure Terraform validation` 52340678593 passed, at the first attempt.

## Outbound port 25 from AKS on a real subscription (007, #290), 2026-12-29

A temporary one-node AKS cluster (Kubernetes 1.36.6, managed NAT gateway, Sweden Central) in a Dev/Test subscription of the company; a pod connected over IPv4. `gmail-smtp-in.l.google.com:25` and `outlook-com.olc.protection.outlook.com:25` timed out; `smtp.office365.com:587` answered. **Port 25 is blocked there.** Azure offers the diagnostic `Port25BlockedInsights` for a virtual network; it was not run, so whether the subscription qualifies and whether a NAT gateway passes port 25 once unblocked are still unknown. The cluster and its resource groups were deleted; `Microsoft.ContainerService` stays registered in that subscription. Nothing of the platform was installed.

## Outbound port 25 unblocked and tried from AKS (007, #290), 2026-12-29

In the same Dev/Test subscription the diagnostic `Port25BlockedInsights`, run through `Microsoft.Help` on an empty virtual network at the owner's request, answered "SMTP Outbound Traffic Qualified and Automatically Enabled On TCP Port 25". Then a new temporary AKS cluster (managed NAT gateway, Sweden Central) reached port 25 of `gmail-smtp-in.l.google.com`, `outlook-com.olc.protection.outlook.com` and a Microsoft 365 domain: each greeted and answered `EHLO`. No mail was sent, so acceptance and spam placement are unknown; the NAT gateway was the managed one, not the one of `infra/azure/aks`. The cluster and its resource groups were deleted.
