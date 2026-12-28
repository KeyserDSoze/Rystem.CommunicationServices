# Tasks: Deployment targets

[Specification](spec.md) · [Plan](plan.md)

**Tests**: For code, scripts and infrastructure, the test task comes first and must be observed failing before implementation. Record command, revision, environment and result in `specs/evidenze.md`; keep a task open until then.

**MVP** = Phases 0–7 (relay, gate GM-A) plus Phases 8–9 (direct-MX, gate GM-B). Tasks stay open until green CI and recorded evidence. Phases 1–7 need no other unimplemented feature, but gate GM-A also needs 006-US-01 (006 T003–T011). Tasks needing a real subscription are under [External acceptance](#external-acceptance). `[P]` means independent work in separate files. "Needs 00X" means blocked until that feature delivers.

## Phase 0 — Decisions and baseline

- [ ] T001 Record the baseline of `tools/azure`, `tools/containers`, `tools/backup` tests and `terraform test` in `specs/evidenze.md`; this is not a Red phase.
- [ ] T002 Confirm the region, hostnames, relay provider and the remaining proposed defaults 007-PD-01–19 and gates; record in `specs/questioni-aperte.md`. Access (007-PD-04, 05, 09) was decided by the owner on 2026-12-24; the subscription type is needed for GM-B only.
- [ ] T003 Write an ADR (next free number) in `adr/` for Azure-first relay order, public Container Apps ingress with operator allow list, managed certificates, the separate installation root and the workstation installer.

## Phase 1 — Migration and role provisioning

- [ ] T004 [US1] Add failing tests in `tests/backend/Applications.Tests/DeploymentRoleProvisioningTests.cs`: migrate an empty schema, provision, pass every MVP capability guard; extra grants fail. 007-AC-01.
- [ ] T005 [US1] Add failing tests in the same file for rerun, resume, upgrade without initial password, concurrent migration, identity mismatch and no secret in arguments or output. 007-AC-02–04.
- [ ] T006 [US1] Add `deploy/database/roles/*.sql`, one per existing capability, with the exact grants in `docs/database-runtime.md`.
- [ ] T007 [US1] Add `deploy/database/provision.sh` with prepare and grant modes (password, local stack) and the Entra token steps of `infra/azure/images/database.sh`.
- [ ] T008 [P] [US1] Extend `tools/azure/test_prepare_sql_principals.py`, then `prepare_sql_principals.py`, to reconcile existing principals by object ID instead of refusing them.
- [ ] T009 [US1] Add the Azure database job image `infra/azure/images/database.Dockerfile`.
- [ ] T010 [US1] Make the grant files authoritative in `docs/database-runtime.md`.

## Phase 2 — Development and test stack

- [ ] T011 [P] [US5] Add failing static tests in `tools/containers/test_dev_stack.py`: loopback ports only, hardening, one-shot order, no default credentials, synthetic relay only. 007-AC-16.
- [ ] T012 [US5] Add `deploy/compose.stack.yml` with PostgreSQL, migration and provisioning one-shots, web, workers, resolver, synthetic TLS relay and per-checkout secret generation.
- [ ] T013 [US5] Write `tools/containers/run-dev-stack-smoke.sh` as a failing check (sign-in, DKIM, API key, send, signature verification), make it pass and add it to `.github/workflows/ci.yml`. 007-AC-08, 007-AC-15.

## Phase 3 — Images

- [ ] T014 [P] [US1] Add failing image tests in `tools/containers/test_image_contract.py`: non-root, digest-pinned bases, no secrets in context or layers, committed lockfile used.
- [ ] T015 [US1] Build the portal from `infra/azure/images/portal.Dockerfile`; commit `src/frontend/package-lock.json` and use `npm ci`.

## Phase 4 — Azure installation foundation (Terraform, offline)

In `infra/azure/install`; each test fails before its resource.

- [ ] T016 [US1] After GM-A: add failing tests, then protected remote Terraform state. 007-FR-003.
- [ ] T017 [US1] Commit reviewed provider lock files.
- [ ] T018 [US1] Add failing `install/tests/install.tftest.hcl`: private data tier, privileged identities on jobs only, private image pull, no password authentication. 007-AC-04.
- [ ] T019 [US1] Add `install/{main,data,identities,jobs}.tf` (Container Apps jobs, Entra administrator).
- [ ] T020 [US1] Removed by the 2026-12-24 decision (no runner VM).
- [ ] T021 [US1] Add failing tests, then the DNSSEC-validating resolver sidecar. The mail VM resolver moves to GM-B. 007-FR-018.
- [ ] T022 [US2] Add failing tests: API public, portal only from operator ranges, open or private ranges rejected, no data service exposed, custom API name records. 007-AC-05, 007-AC-20.
- [ ] T023 [US2] Add the external environment, ingress, allow list and DNS records; bind the managed certificate in the installer.
- [ ] T024 [US2] Removed by the 2026-12-24 decision (no VPN).

## Phase 5 — Azure web, API and workers

- [ ] T025 [US2] Add failing tests for the rendered edges: client address from the platform hop, spoofed `X-Forwarded-For`, route admission (including 003 event polling once it exists). 007-AC-07.
- [ ] T026 [US2] Render `deploy/nginx/*.conf` for the platform ingress in `install/apps.tf`.
- [ ] T027 [US2] Add failing tests for the edge sidecars, loopback trusted proxy and internal TLS; then add the API application. 007-AC-07.
- [ ] T028 [US2] Add failing tests, then the portal application with DKIM and relay configuration; the served-expiry setting of 006 follows that feature. 007-AC-06.
- [ ] T029 [US3] Add failing tests, then the dispatch, DNS refresh and retention applications.
- [ ] T030 [US1] Document a settings example that selects the MVP set, with a combined mocked test. 007-AC-01.

## Phase 6 — One installation command

- [ ] T031 [P] [US1] Add failing tests in `tools/azure/test_seed_secrets.py`: create only missing items, never replace encryption keys, nothing printed. 007-AC-02, 007-AC-04.
- [ ] T032 [US1] Add `tools/azure/seed_secrets.py` and the seed job; create the Data Protection key by ARM deployment.
- [ ] T033 [US1] Add failing tests in `tools/azure/test_install.py`: invalid settings, confirmation, step order, resume, rerun without change, no password in arguments. 007-AC-01–03.
- [ ] T034 [US1] Add `tools/azure/install.py`.
- [ ] T035 [US1] Write `docs/azure-install.md`: prerequisites, roles, costs, the command, DNS records, first sign-in, removal; link from `docs/azure-deployment.md`.
- [ ] T036 [US1] Extend `.github/workflows/terraform.yml` for the installation root and new tool tests.

## Phase 7 — Operations: upgrade, rollback, restore, alerts

- [ ] T037 [P] [US4] Add failing tests in `tools/azure/test_install.py` for upgrade order, recorded restore point and refusal of unsafe rollback. 007-AC-12, 007-AC-13.
- [ ] T038 [US4] Implement upgrade and rollback in `tools/azure/install.py` using `release_rollback.py` and `reconcile_release_inventory.py`, extended (tests first) for this topology.
- [ ] T039 [US4] Add failing tests, then a restore mode with workers disabled and mail egress denied, extending `tools/azure/review_restore_evidence.py`. 007-AC-14.
- [ ] T040 [P] Add failing tests, then `install/alerts.tf`. 007-FR-022.
- [ ] T041 [US4] Write `docs/azure-operations.md`: alerts, rotation, upgrade, rollback, restore.

## Phase 8 — Direct-MX delivery (needs 002, 003, 004, 006-US-02)

- [ ] T042 [US3] Add failing tests in `install/tests/mail-vm.tftest.hcl`: static public IP, no NAT gateway, reverse FQDN only with declared forward record, no inbound unless enabled. 007-AC-09.
- [ ] T043 [US3] Add public egress and reverse FQDN to `install/mail-vm.tf`.
- [ ] T044 [US3] Add failing unit-file and static tests, then delivery units in `deploy/mail-vm/` using the `mailhost` image stage of feature 002, meeting the host contract. Needs 002.
- [ ] T045 [US3] Add `PostgresDelivery` to `deploy/database/roles/`, `install/identities.tf` and principal mapping, tests first. Needs 002.
- [ ] T046 [US3] Add failing tests, then the relay credential key slot and MailHost use of pinned vault secrets and managed database identity. Needs 002.
- [ ] T047 [US3] Add `delivery` to `deploy/compose.stack.yml` with scripted and Postfix peers. Needs 002.
- [ ] T048 [US3] Add failing Terraform tests, then the mail VM public IP, inbound TCP 25 rule (also when `delivery` runs outside Azure) and delivery of the pinned operator chain and key from Key Vault to protected files. 007-AC-11. Needs 006-US-02 (006 T012–T016).
- [ ] T049 [US3] Add failing unit-file and static tests, then the bounce-only `mx` unit in `deploy/mail-vm/` and `deploy/compose.stack.yml`: return-path domain only, `FileCertificateSource` settings, the restricted database capability defined by 002 and 004 with identity and principal mapping, no mailboxes, object storage or ClamAV. 007-AC-11. Needs 004 phases 1, 2 and 6 (004 T001–T026).
- [ ] T050 [US3] Add the bounce host MX and address records to the deployment report and `docs/azure-install.md`, with certificate file rotation steps.
- [ ] T051 [US3] Add failing tests that no deployment input can mark direct-MX available without the 002 preflight, then wire its settings (echo URL, probe domains, blocklists). 007-AC-10. Needs 002.
- [ ] T052 [US3] Retire the Container Apps dispatch worker from the MVP selection once delivery is accepted; test first that only one path is configured.

## Phase 9 — External delivery host (only if the subscription is not eligible)

- [ ] T053 [US3] Add failing Terraform tests, then the site-to-site VPN connection and NSG rules allowing only PostgreSQL and required private endpoints from the host.
- [ ] T054 [US3] Add failing tests, then an explicit system-assigned (Azure Arc) identity mode for database authentication and its principal mapping.
- [ ] T055 [US3] Add failing static tests, then `deploy/external-delivery/compose.yml` with `delivery` for kind `direct`, resolver and protected key files. 007-AC-09.
- [ ] T056 [US3] Document host requirements, static IP, PTR, key transfer and rotation, patching and hardening in `docs/azure-install.md`.

## External acceptance

These need a real subscription, DNS, certificates or hosts, cost money or expose public endpoints. Each needs explicit operator approval, synthetic data and recorded evidence.

- [ ] T057 [GM-A] Install into a dedicated subscription; rerun; install a second environment. 007-SC-001.
- [ ] T058 [GM-A] Verify public exposure, the portal refused outside the allow list, managed identities, role guards, secret custody, private DNS and client-address limits. 007-SC-002.
- [ ] T059 [GM-A] Configure a real domain in the portal, send through the relay to independent providers and record SPF, DKIM and DMARC; run 006 T018–T019. 007-AC-08, 007-AC-20.
- [ ] T060 [GM-A] Restore drill, upgrade and rollback. 007-SC-004.
- [ ] T061 [GM-B] Set reverse DNS on the chosen egress address and pass the 002 preflight on the real host; otherwise record direct-MX as unavailable.
- [ ] T062 [GM-B] Verify the bounce listener from the Internet: STARTTLS with and without SNI (006 T020), relaying refused, certificate files replaced without restart. 007-AC-11.
- [ ] T063 [GM-B] Send directly to independent providers, record authentication and TLS results, process a real bounce, exercise pause and limits. 007-SC-003.
- [ ] T064 [GM] Record the MVP gate in `specs/evidenze.md` and update `specs/README.md`.

## Phase 10 — Post-MVP roles (needs 001, 003, 004, 008, 009)

- [ ] T065 [US5] Add SeaweedFS S3, ClamAV (explicit size limits, `AlertExceedsMax`), `mx`, `submission`, `imap`, telemetry and test peers to `deploy/compose.stack.yml`, static tests first.
- [ ] T066 [US6] Add failing tests, then opt-in `Secrets__Directory` key-per-file loading in the application host and MailHost.
- [x] T067 Decide VM plus load balancer versus AKS for public mail ports on Azure in an ADR; then Terraform tests and resources with preserved client IP, Blob content adapter and ClamAV. One VM without load balancer: ADR 0264 amendment, Phase 13.
- [ ] T068 Extend `tools/backup` and `tools/azure` recovery checks, tests first, for message content references and delayed object deletion.
- [x] T069 Add failing tests, then the webhook sender worker (profile `Webhooks`, identity, `PostgresWebhookDispatch` grants, webhook secret key slot). 007-PD-17. Done in the chart, Terraform and installer of AKS with 003 (2026-12-27).

## Phase 11 — Kubernetes (the Azure installation since 2026-12-26)

- [x] T070 [US6] Add failing tests in `tools/azure/test_chart.py`: input schema, hardening, roles off by default, no bundled data services, Services, probes, grace periods, disruption budgets, default-deny policies. No PROXY protocol: `externalTrafficPolicy: Local` keeps the client address.
- [x] T071 [US6] Add `deploy/helm/rystem-mail/` chart, schema and web, database job and worker templates.
- [x] T072 [US6] Add `delivery`, `mx`, `submission`, `imap` and ClamAV templates as their features land.
- [ ] T073 [US6] Write `tools/kubernetes/run-cluster-acceptance.sh` failing first: mail flows, client IP, drain during `DATA` and `IDLE`, node drain, denied paths; make it pass and add to CI. 007-AC-17, 007-AC-18.
- [ ] T074 [US6] Write `docs/kubernetes-deployment.md`.
- [ ] T075 [US6] External: accept on a real multi-node cluster with a real load balancer (G1).

## Phase 12 — AWS and Google Cloud (after Kubernetes)

- [ ] T076 [US7] Add failing Terraform tests, then `infra/aws/` (EKS, NLB, RDS, S3, registry, secrets, static egress).
- [ ] T077 [US7] Add failing tests, then an explicit workload-identity S3 credential mode.
- [ ] T078 [US7] Add failing Terraform tests, then `infra/gcp/` with `delivery` on VMs with static address and PTR.
- [ ] T079 [US7] Add failing conformance tests, then a native Google Cloud Storage adapter of `IContentStore`. 007-AC-19.
- [ ] T080 [US7] Write `docs/aws-deployment.md` and `docs/gcp-deployment.md`; add Terraform CI jobs.
- [ ] T081 [US7] External: AWS acceptance including port 25 request and object-store conformance (G2).
- [ ] T082 [US7] External: Google Cloud acceptance including port 25 verification and PTR (G3).

## Phase 13 — Optional mail server (owner decision 2026-12-25)

Covers for this installation T042–T046 and T048 (with certificates obtained on the server). Evidence in `specs/evidenze.md`. The installation of this phase was replaced by the AKS one and removed ([ADR 0275](../../adr/0275-aks-chart-terraform-and-installer.md)).

- [x] T083 [US3] Failing tests, then managed database identities for the mail hosts and the portal's mail maintenance.
- [x] T084 [US3] Failing tests, then the database job for mail roles and `pg_trgm`, the content key and the scanner image.
- [x] T085 [US1] Failing mocked tests, then `install/mail.tf` and the mail settings of portal and workers. 007-FR-028.
- [x] T086 [US1] Failing tests in `tools/azure/test_mail_server.py`, then `vm/mail.sh`, including recovery after a crash. 007-FR-029.
- [x] T087 [US1] Failing tests in `tools/azure/test_install.py`, then install, update, reverse DNS and removal in `tools/azure/install.py`.
- [x] T088 [US1] Local rehearsal with stand-ins: relay only, with mail, update from schema 55, crash, removal; browser mail and direct delivery flows.
- [x] T089 [US1] Document inputs, DNS, keys, cost, removal and limits in `docs/azure-install.md`.
- [ ] T090 [GM-B] Run it on a real subscription: certificate, identities, reverse DNS, receive and send with external providers and mail programs.
- [ ] T091 [US4] Alerts for the mail server, served certificate expiry and a tested restore of stored mail.

## Phase 14 — AKS, round 1: the application runs in several copies (owner decision 2026-12-26)

[ADR 0274](../../adr/0274-azure-kubernetes-installation-and-scaling.md). Evidence in `specs/evidenze.md`.

- [x] T092 [US6] Failing tests, then drain of the web dispatcher, delivery and listeners, probes while draining, and the shared key ring requirement on Kubernetes. 007-FR-030, FR-032.
- [x] T093 [US6] Failing tests, then explicit workload identity and bounded database pools. 007-FR-033.
- [x] T094 [US6] Failing tests, then schema 70: scaling signals, direct-delivery turns, translated egress and cleanup of hosts that are gone.
- [ ] T095 [US6] Failing tests, then the Helm chart, AKS Terraform and installer with the economy and high-availability presets (with T070–T074). 007-FR-031. Built and rehearsed (`specs/evidenze.md`); T073 and T074 are open.
