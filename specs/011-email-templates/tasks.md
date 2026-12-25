# Tasks: Email templates

[Specification](spec.md) · [Plan](plan.md)

Tests come first in every phase: add them, observe the expected failure, implement, refactor. Each phase ends with the full solution (and Playwright where the portal changes) green, evidence in `specs/evidenze.md`, and can be committed on its own. Templates stay disabled by default. Migrations take the next free number.

**Order**: phases 1–10 are the MVP. Phase 5 follows feature 001 Phases 4 and 6 (Cc/Bcc/Reply-To, OpenAPI); the HTML dispatch fix it also needs is delivered (`c3c3442`). Phase 7 follows feature 002 Phase 5 (T023–T025). Phase 8 follows feature 002 T037–T040 and includes its T038a–T039a. Phases 11–12 are Later.

## Phase 1 — MVP: baseline and decisions

- [x] T001 Record the existing `Domains.Tests`, `Applications.Tests` and Playwright baseline in `specs/evidenze.md` (not a Red phase).
- [x] T002 Write the template ADR (next free number in `adr/`): language, engine choice, escaping positions, request fingerprint, frozen rendering, restriction model, test send through feature 002 and database capability.

## Phase 2 — MVP: template engine [US1, US2]

### Tests first

- [x] T003 [P] [US2] Add `tests/backend/Domains.Tests/TemplateParserTests.cs`: every syntax form, `\{{`, errors with line/column, `{{{`, crossed blocks, node and depth limits (011-FR-005).
- [x] T004 [P] [US2] Add `tests/backend/Domains.Tests/TemplateValueTests.cs`: allowed types, integer range, depth, count and size bounds, duplicate keys, invalid Unicode.
- [x] T005 [P] [US2] Add `tests/backend/Domains.Tests/TemplateRendererTests.cs`: all escape modes, truthiness, `each`/`this`/`@root`, missing and wrong type, subject control and bidirectional characters, iteration and output bounds, hostile corpus (011-AC-11–13, 011-SC-003).

### Implementation

- [x] T006 [US2] Add `src/backend/Domains/Templates/TemplateLimits.cs` and `TemplateValue.cs`.
- [x] T007 [US2] Add `src/backend/Domains/Templates/TemplateParser.cs`.
- [x] T008 [US2] Add `src/backend/Domains/Templates/TemplateRenderer.cs`.

## Phase 3 — MVP: HTML positions and text fallback [US1]

- [x] T009 [US1] Add `tests/backend/Applications.Tests/TemplateCompilerTests.cs`: every allowed and forbidden position, unquoted values, URL prefixes, blocks crossing positions, malformed HTML (011-AC-03, 011-AC-13).
- [x] T010 [US1] Add text derivation and warning tests in `tests/backend/Applications.Tests/TemplateTextFallbackTests.cs`: links, lists, blocks preserved, derived source compiles (011-AC-04, 011-FR-015).
- [x] T011 [US1] Add `src/backend/Business/Templates/ITemplateHtmlInspector.cs` and `TemplateCompiler.cs`.
- [x] T012 [US1] Add `src/backend/Infrastructures/Templates/MimeKitTemplateHtmlInspector.cs` (positions, text derivation, warnings).

## Phase 4 — MVP: template storage and admin API [US1, US4]

### Tests first

- [x] T013 [US1] Add `tests/backend/Applications.Tests/TemplatePersistenceTests.cs`: RLS isolation, one draft, immutable published content, numbering, limits, revisions, audit without content, upgrade from the current schema, restricted grants (011-AC-01, 011-AC-02, 011-AC-05, 011-AC-06).
- [x] T014 [US1] Add `tests/backend/Applications.Tests/TemplateAdminHttpTests.cs` (reuse or extract the PostgreSQL host fixture of `AdminHttpTests.cs`): session, CSRF, forced password change, foreign IDs, error shapes, 256 KiB save limit with other routes still 64 KiB, disabled capability returns 404.
- [x] T015 [US4] In the same files: scope `all`/`selected`, foreign or unknown sender and key IDs, list limits.

### Implementation

- [x] T016 [US1] Add `src/backend/Business/Templates/ITemplateStore.cs` and `TemplateService.cs`.
- [x] T017 [US1] Add the template tables migration in `src/backend/Infrastructures/Administration/AdministrationMigration<next>.cs`; update `PostgresAdministratorStore.cs`, `TenantDatabase.cs`, `RuntimeDatabaseGuard.cs` and `src/backend/Applications/Administration/RestoredDatabaseVerification.cs`.
- [x] T018 [US1] Add `src/backend/Infrastructures/Templates/PostgresTemplateStore.cs`.
- [x] T019 [US1] Add `src/backend/Applications/Email/TemplateEndpoints.cs` (all routes except preview and test) and `EmailTemplatesConfiguration.cs`; map in `Administration/AdminEndpoints.cs` and register in `Program.cs`.
- [x] T020 [US1] Extend `tools/containers/test_admin_route_contract.py` for `:int`, add the routes and the large-body location to `deploy/nginx/admin-nginx.conf`, extend `tools/containers/run-admin-edge-smoke.sh`.
- [x] T021 [US1] Write `docs/email-templates.md`; add tenant grants to `docs/database-runtime.md`; record evidence.

## Phase 5 — MVP: send with a template [US2, US4]

### Tests first

- [x] T022 [US2] Add `tests/backend/Domains.Tests/TemplateRequestFingerprintTests.cs`: pinned vectors, key order independence, list order, omitted versus explicit version, omitted versus empty variables.
- [x] T023 [US2] Add `tests/backend/Applications.Tests/TemplateSendHttpTests.cs`: strict parsing, mixed members, every error code, nothing enqueued on failure, rendered limits and empty parts, `template_unavailable` cases indistinct (011-AC-07, 011-AC-11–15).
- [x] T024 [US2] Same file: replay after publish, retire, archive, restriction change and payload purge; inline/template cross-replay; concurrent first requests across a publish; retire between read and enqueue; suppression, quota and throttle unchanged (011-AC-08–10, 011-SC-002).
- [x] T025 [US4] Same file: sender and key restrictions, rotated key, later restriction does not affect queued mail (011-AC-20–22).
- [ ] T026 [US2] Add a templated message to `tests/backend/Applications.Tests/SmtpTlsAcceptanceTests.cs` and check that the worker claims and dispatches it unchanged (011-SC-001); extend `OpenApiContractTests.cs` (011-FR-019). Open for the TLS acceptance test; so far covered by `Mail/TemplateDispatchTests.cs` (worker, DKIM, fake SMTP peer, runs in the normal suite); no templated message goes through the TLS lab yet, which stays with T052.

### Implementation

- [x] T027 [US2] Add `src/backend/Domains/Templates/TemplateRequestFingerprint.cs`.
- [x] T028 [US2] Add the send migration: outbox columns, same-signature replacement of the inline enqueue, and the three template functions.
- [x] T029 [US2] Add `src/backend/Business/Templates/ITemplateSendStore.cs`, `TemplatedSendService.cs` and `src/backend/Infrastructures/Email/PostgresTemplateSendStore.cs`; make the grant guard in `PostgresEmailOutboxStore.cs` depend on the flag.
- [x] T030 [US2] Update `src/backend/Applications/Email/PublicEmailEndpoints.cs`, `PublicEmailApiConfiguration.cs` and `openapi/email-v1.json`.
- [x] T031 [US2] Update `docs/public-email-api.md`, `docs/email-submission.md`, `docs/email-templates.md` and `docs/database-runtime.md` (conditional grants); record evidence.

## Phase 6 — MVP: preview and portal [US1, US3, US4]

### Tests first

- [x] T032 [US3] In `TemplateAdminHttpTests.cs`: preview of draft and version, missing variables, warnings, nothing enqueued, no content in logs (011-AC-16).
- [x] T033 [P] [US1] Add `src/frontend/tests/templates.spec.ts`: create, save with error position, conflict, publish, activate, retire, restriction, archive, unavailable state, `en`/`it`, nothing in browser storage; extend `tests/navigation.spec.ts`.
- [x] T034 [P] [US3] Add `src/frontend/tests/template-preview.spec.ts`: sample variables form, sandbox attributes, script not executed, no remote request (011-AC-17).

### Implementation

- [x] T035 [US3] Add the preview route in `TemplateEndpoints.cs`, its use case in `TemplateService.cs` and its NGINX admission.
- [x] T036 [US1] Add `src/frontend/TemplatePanel.tsx`; update `api.ts`, `i18n.ts`, `PortalNavigation.tsx` and `App.tsx`.
- [x] T037 [US3] Add `src/frontend/TemplateEditor.tsx` with sandboxed preview.
- [x] T038 [US1] Update `docs/frontend.md` and `docs/email-templates.md`; record evidence.

## Phase 7 — MVP: test send [US3]

Needs feature 002 T023–T025 (portal test send and message detail).

- [x] T039 [US3] Add `tests/backend/Applications.Tests/TemplateTestSendTests.cs`: administrator identity and no API key, draft revision check, foreign, disabled or unpermitted sender, key restriction not applied, suppression, quota, test rate limit, one message per `requestId`, audit, `portal_test` origin (011-AC-18, 011-AC-19).
- [x] T040 [US3] Extend `src/frontend/tests/template-preview.spec.ts` with sender selection, send, status and errors.
- [x] T041 [US3] Add `rystem_admin_outbox_template_test_enqueue` (migration), `src/backend/Business/Templates/TemplateTestSendService.cs`, the route in `TemplateEndpoints.cs` and NGINX admission.
- [x] T042 [US3] Add test send to `TemplateEditor.tsx` and `api.ts`; document it in `docs/email-templates.md`; record evidence.

## Phase 8 — MVP: unsubscribe link [US2]

Needs feature 002 T037–T040. The link step in the send flow and `template-request.v2` are feature 002's T038a–T039a (`TemplatedUnsubscribeTests.cs`, 011-AC-25); run them after T046 and before T047.

- [x] T043 [US2] Add failing tests: `@unsubscribeUrl` in `TemplateParserTests.cs` and `TemplateRendererTests.cs` (absent, `if`, inside `each`, refused in subject, not suppliable by variables) and positions in `TemplateCompilerTests.cs` (011-AC-26).
- [x] T044 [US2] Add failing tests: inert link with no token and no headers in preview (`TemplateAdminHttpTests.cs`) and test send (`TemplateTestSendTests.cs`). Both are covered by one test in `Mail/TemplateTestSendTests.cs`, which previews through the same service.
- [x] T045 [US2] Add the system value in `TemplateParser.cs`, `TemplateRenderer.cs` and `TemplateCompiler.cs`.
- [x] T046 [US2] Supply the inert link in `TemplateService.cs` and `TemplateTestSendService.cs`.
- [x] T047 [US2] After 002 T039a: confirm `unsubscribe` with `templateId` in `openapi/email-v1.json`, update `docs/email-templates.md` and `docs/public-email-api.md`; record evidence.

## Phase 9 — MVP: Azure and packaging

- [x] T048 Add failing checks in `infra/azure/network/tests/database-app.tftest.hcl`, `email-api-app.tftest.hcl` and `tools/azure/test_email_role_contract.py` for the template flags (off by default).
- [x] T049 Update `infra/azure/network/database-app.tf`, `email-api-app.tf` and `email-capability-contract.tf`; keep flags disabled in `example.tfvars.example`.
- [x] T050 Add the opt-in settings to `deploy/compose.yml` and `deploy/compose.admin.yml`; update `docs/container-deployment.md` and `docs/azure-deployment.md` with upgrade, grant, enable and rollback order. `compose.admin.yml` needs no setting (it only runs NGINX). The one-command installation (`infra/azure/install`, `tools/azure/install.py`) has its own `email_templates` setting, including the grant job.
- [x] T051 Run the Terraform, container and route-contract checks and record evidence (no cloud apply implied).

## Phase 10 — MVP acceptance

- [ ] T052 Run the full solution, Playwright and TLS/Postfix labs: publish in the portal, send through two senders, replay after republish, independent DKIM and MIME check (011-SC-001, 011-SC-002).
- [ ] T053 Verify tenant isolation, denied access and absence of content, variables and addresses in logs, metrics and audit (011-SC-004).

### External acceptance (needs real infrastructure; do not close from local labs)

- [ ] T054 On the Azure deployment, apply the grants, enable templates, publish and test-send through the production relay.
- [ ] T055 Send templated messages with published SPF, DKIM and DMARC to at least two major providers; record authentication, rendering and placement (011-SC-005).

### MVP release gate

- [ ] T056 Enable templates in production only after T052–T055 are recorded, CI is green and the product owner has reviewed the [proposed defaults](spec.md#proposed-defaults-review).

## Phase 11 — Later: locales [US5]

- [ ] T057 [US5] Add failing tests: locale format and resolution in `TemplateSendHttpTests.cs`, per-locale publish in `TemplatePersistenceTests.cs`, fingerprint with locale in `TemplateRequestFingerprintTests.cs`, editor in `src/frontend/tests/templates.spec.ts` (011-AC-23).
- [ ] T058 [US5] Add per-locale content to `TemplateService.cs`, `PostgresTemplateStore.cs`, `TemplateEndpoints.cs` and `deploy/nginx/admin-nginx.conf` if routes change.
- [ ] T059 [US5] Add `locale` resolution to the template functions (migration), `TemplatedSendService.cs`, `PublicEmailEndpoints.cs` and `openapi/email-v1.json`.
- [ ] T060 [US5] Update `TemplateEditor.tsx`, `api.ts`, `i18n.ts`, docs and evidence.

## Phase 12 — Later: larger rendered HTML [US6]

- [ ] T061 [US6] Add failing tests at 32 KiB and 102,400 bytes: `EmailSubmissionTests.cs`, `TemplateSendHttpTests.cs`, `MailKitEmailTransportTests.cs`, `DkimMimeSignerTests.cs`; inline limit unchanged (011-AC-24).
- [ ] T062 [US6] Add the rendered-content factory in `EmailSubmission.cs`, use it in `PostgresOutboxWorkerStore.cs`, raise the database check for templated rows and `OutboundEmail.MaximumMimeBytes`.
- [ ] T063 [US6] Update the spec limits, ADR, docs and evidence; repeat the relay acceptance with a maximum-size message.
