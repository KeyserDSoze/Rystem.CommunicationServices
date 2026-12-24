# Implementation Plan: Email templates

**Branch**: `main` | **Feature Directory**: `specs/011-email-templates` | **Date**: 2026-12-24 | **Spec**: [spec.md](./spec.md)

## Summary

Add a small pure template engine in Domains, tenant-scoped versioned template storage with admin API and portal, and a template form of the public send request that renders **before** enqueue into the existing outbox. The worker, composer, DKIM and transport are unchanged: an accepted templated message is an ordinary message with rendered content, plus a request fingerprint used only for replay.

## Technical Context

**Language/Version**: .NET 11 (`global.json`); TypeScript portal (Expo, Tamagui)
**Primary Dependencies**: ASP.NET Core, Npgsql, MimeKit 4.18.2 (`MimeKit.Text.HtmlTokenizer`). No new NuGet or npm package.
**Storage**: PostgreSQL only
**Testing**: xUnit domain tests; Applications tests with real PostgreSQL (`TEST_POSTGRES`); Playwright; TLS relay lab
**Target Platform**: Linux containers; Azure for the MVP, Docker/on-premises preserved
**Project Type**: Modular monolith, REST API, web portal
**Performance/Scale**: Rendering is bounded by the limits and runs inside the existing 32-request, 20-second public budget. No template cache in the MVP.
**Constraints**: Deny by default, tenant isolation, no payload logging, unchanged inline contract, exact database grants

## Constitution Check

- [x] Domain boundaries: engine is pure in `Domains/Templates`; ports and use cases in `Business/Templates`; MimeKit and PostgreSQL in `Infrastructures`; HTTP in `Applications`.
- [x] TDD: every phase starts with failing tests.
- [x] Tenant isolation: RLS tables, restricted functions, one indistinct unavailable answer.
- [x] Privacy: variables are never persisted or logged; rendered content follows existing retention.
- [x] Retries: replay is decided before rendering; SMTP uncertainty behavior is untouched.
- [x] ADR and docs are tasks of the same phases.

## Design and Research

### Engine choice

| Option | Observation (NuGet and advisories, checked 2026-12-24) | Verdict |
| --- | --- | --- |
| Scriban 7.x | Maintained, but a full scripting language; several 2026 resource-exhaustion CVEs reachable by template authors. | Rejected: surface far exceeds "logic-less". |
| Fluid 3.0 (Liquid) | Maintained, good parser and step limits; filters, assignment, includes and ranges; encoding and output bounds need configuration and wrapping. | Rejected for MVP; preferred fallback if richer features are needed. |
| Handlebars.Net 2.5 | Maintained; helpers and partials; compiles templates into delegates. | Rejected: code generation from tenant input. |
| Stubble.Core 1.10 (Mustache) | Logic-less, but no release since 2022; missing-value and bound rules would still need our code. | Rejected. |
| In-house | Parser and renderer over our own value tree, a few hundred lines. | **Chosen. Proposed default (review).** |

Reasons: the required behavior is mostly what libraries do not provide (position-aware HTML and URL rules, strict missing values, output and iteration bounds, a canonical value model shared with the fingerprint, no reflection over objects). The HTML position analysis is needed with any option and uses a maintained tokenizer we already ship. Cost: we own the parser; mitigate with a hostile-input corpus and randomized tests, and do not grow the language. If helpers, formatting or partials are requested, adopt Fluid behind the same Business port instead of extending the engine.

### Engine structure

- `TemplateValue`: immutable tree (null, boolean, integer, string, list, object) with bounds and canonical encoding. JSON is converted at the application boundary.
- `TemplateParser`: source → node tree with line/column errors. No regular expressions with backtracking.
- `TemplateRenderer`: nodes + value + system values (`@unsubscribeUrl`, supplied by the server, never from variables) + a per-placeholder escape mode (`Raw`, `Subject`, `Html`, `UrlStart`, `UrlPart`, `UrlPartMailto`) → bounded string or a typed error.
- `ITemplateHtmlInspector` (Business port), `MimeKitTemplateHtmlInspector` (Infrastructures): replaces each tag with a marker, tokenizes, and reports the position of each marker (text, quoted attribute name/value, forbidden). A marker containing a space exposes unquoted attribute values, which split into an extra attribute. The compiler then assigns escape modes and rejects forbidden or crossed positions.
- Text derivation uses the same tokenizer at publish: drop script/style, block elements to newlines, links as `label (url)`, placeholders and blocks preserved; the result must compile as a text template. A URL placeholder in derived text is not percent-encoded; the preview shows the result and the author can write the text part instead.

### Request fingerprint

Stored separately from the content fingerprint. `lp` is a big-endian uint32 length plus strict UTF-8; counts are uint32 big-endian.

```text
SHA-256(
  lp("rystem.email.template-request.v1") lp(senderId:N) lp(from)
  count(to) lp(to)*  count(cc) lp(cc)*  count(bcc) lp(bcc)*  count(replyTo) lp(replyTo)*
  lp(templateId:N) uint32(requestedVersion | 0) lp(requestedLocale | "")
  value(variables)
  count(attachments) descriptorDigest[32]* )

with unsubscribe: tag "rystem.email.template-request.v2", the same layout, then
  lp(mode) lp(url|"") lp(mailto|"")       -- normalized as feature 002 defines

value: 00 null | 01 false | 02 true | 03 int64be | 04 lp(string, CRLF→LF)
     | 05 count value* | 06 count (lp(key) value)*   -- keys in ordinal UTF-8 byte order
```

Address normalization is that of `EmailSubmission`. Lists not yet supported are encoded with count 0, so attachments and locales need no new version. A request without `unsubscribe` always uses v1, and v1 never changes. The hosted token is not included. The version numbers are those reserved in feature 001's [fingerprint versions](../001-outbound-content/spec.md#idempotency-fingerprint-versions).

Why two digests: `email_outbox.fingerprint`/`fingerprint_version` keep meaning "digest of the stored content" (001's v1–v4, applied to the rendered result, which includes any link in the body), so the worker integrity check works unchanged. `request_fingerprint` (null for inline messages) alone decides templated replay.

### Send flow

1. Ingress admission, strict parsing, sender authorization (as today); normalize `unsubscribe` with feature 002's `UnsubscribeRequest`.
2. Compute the request fingerprint from what the caller sent and decide replay. `template_replay`: duplicate → 202 with stored message ID and version, and no token is created; conflict → 409; none → continue.
3. `template_read`: returns content of the requested or current published version if template, sender and key allow it; else `template_unavailable`.
4. Set the system value `@unsubscribeUrl` (never part of the variables): with `hosted`, the URL of a new link from feature 002's `IHostedUnsubscribeLinks.Create()` (token and URL, nothing written); with `custom`, the normalized `url`, or with only `mailto` the header's `mailto:` URI; without `unsubscribe`, missing.
5. Compile and render; build a normal `EmailSubmission` with the options and token (final guard).
6. `template_enqueue` in one transaction: lock tenant, re-check authorization, replay (concurrent first requests), template state and restriction, then call the existing inline enqueue (suppression, unsubscribes, capacity, rate, insert), which stores the message, the token and its hash, and set the template columns and request fingerprint on the new row. On a lost race or any failure the token is discarded and never resolves.

Two concurrent first requests may render different versions; the first commit wins and the other receives its message as a duplicate. The flow matches feature 002's [templates and the hosted link](../002-tenant-delivery/plan.md#templates-and-the-hosted-link); 002 owns the headers, signing, token tables and hosted page.

### Database

Migrations take the next free number; none is reserved.

- Admin migration: `email_templates`, `email_template_versions`, `email_template_contents` (key includes `locale`, `''` = default), `email_template_senders`, `email_template_keys`, `email_template_audit`; all with RLS and tenant foreign keys; unique non-archived name; one draft per template; a trigger rejects changes to contents and sample values of non-draft versions and backward state transitions. Admin mutations lock the tenant row, as existing administration does, which serializes them with enqueue.
- `TenantDatabase.ValidateAsync`: add the six tables to the RLS list (19 today) and forbid excess privileges; `RuntimeDatabaseGuard.ValidateAsync`: add them to the no-grant list (33 today).
- Send migration: `email_outbox` gains `request_fingerprint bytea`, `template_id uuid`, `template_version integer`, `template_locale text`, all null or all set. No foreign key to templates. Retention needs no change: rendered payload is purged as today; these four columns stay until the row is deleted.
- `rystem_api_key_outbox_enqueue` is replaced with the **same signature** (grants preserved) so that an inline replay also requires `request_fingerprint IS NULL`.
- New `SECURITY DEFINER` functions: `rystem_api_key_outbox_template_replay`, `rystem_api_key_outbox_template_read`, `rystem_api_key_outbox_template_enqueue`. Key permission walks `email_api_keys.replaced_by` backwards, at most 100 steps.
- The functions are granted to the existing `PostgresEmailOutbox` role, only when templates are enabled. `PostgresEmailOutboxStore.ValidateAsync` requires exactly one function when disabled and exactly four when enabled. This avoids a new database identity on Azure. **Proposed default (review).**

### Admin API

Under `/api/admin/email/templates`, ready-administrator policy, CSRF on every POST, mapped only when `EmailTemplates:Enabled`, in `src/backend/Applications/Email/TemplateEndpoints.cs`.

| Route | Purpose |
| --- | --- |
| `GET ""?after&limit`, `POST ""` | List, create (`name`). |
| `GET /{id}`, `GET /{id}/versions/{version:int}` | Metadata, versions, restriction; content, referenced variables, warnings. |
| `POST /{id}/draft`, `/draft/save`, `/draft/delete`, `/draft/publish` | Create (optionally from a version), save, discard, publish; `expectedRevision`. |
| `POST /{id}/versions/{version:int}/activate`, `/retire` | Choose the current version, retire. |
| `POST /{id}/usage`, `/archive` | Restriction, archive; `expectedRevision`. |
| `POST /{id}/preview` | `version`, `variables` → rendered parts and warnings. |
| `POST /{id}/test-send` | `version`, `senderId`, `recipient`, `variables`, `requestId` → `messageId`. Status is read through feature 002's message detail. |

Errors: 400 with `code` (`invalid_template` carries `part`, `line`, `column`, `reason`; the variable codes of the public API), 403, 404, 409 as other admin routes.

`draft/save` and `preview` allow a 256 KiB body through request-size endpoint metadata and an exact NGINX location (`client_max_body_size` and `client_body_buffer_size` 256k, so content is not spooled to disk); the global 64 KiB limits stay. Every route is added to the `admin-nginx.conf` allow-list. `tools/containers/test_admin_route_contract.py` supports only `:guid` today and is extended for `:int`.

### Test send

Follows feature 002's portal test send: the tenant administrator identity authorizes it, the administrator chooses a sender, and no API key is involved. The admin host compiles and renders the version or draft, then calls `rystem_admin_outbox_template_test_enqueue`, which re-checks under the tenant lock the draft revision, template state and sender restriction (key restrictions do not apply) and enqueues through 002's `rystem_admin_outbox_test_enqueue` (administrator, tenant, sender, domain, suppression, quota; `origin = portal_test`, no key), setting the template columns. It is the only way to enqueue from a draft. `requestId` makes it idempotent per tenant; 002's rate limit and audit apply. `@unsubscribeUrl` is `https://unsubscribe.invalid/preview` here and in preview: no token, no headers. It needs no public-API or key capability in the `Administration` profile.

### Portal

`TemplatePanel.tsx` (list, versions, restriction, publish/activate/retire/archive) and `TemplateEditor.tsx` (subject/HTML/text editor, sample variables generated from referenced names, preview, test send), section `templates` in `PortalNavigation.tsx`, `en`/`it` strings. No template content or variables in browser storage. HTML preview is web only: an `iframe` with empty `sandbox`, `srcdoc` and a `default-src 'none'; style-src 'unsafe-inline'; img-src data:` policy; remote images show as placeholders. Other platforms show text only. A disabled capability (404) shows "unavailable", as DKIM does.

### Later phases

- **Locales**: the storage key and fingerprint slot already exist; add admin content per locale, `locale` in the send request and response, and resolution in `template_read`.
- **Higher HTML ceiling**: a rendered-content factory in `EmailSubmission` with 102,400 bytes used by template send and by worker reconstruction of templated rows; database check raised for rows with `template_id`; `OutboundEmail.MaximumMimeBytes` raised to 256 KiB (superseded if feature 001's large-message pipeline exists).

### Expected project paths

```text
src/backend/Domains/Templates/{TemplateValue,TemplateParser,TemplateRenderer,TemplateLimits,TemplateRequestFingerprint}.cs
src/backend/Business/Templates/{ITemplateStore,ITemplateSendStore,ITemplateHtmlInspector,TemplateCompiler,TemplateService,TemplatedSendService,TemplateTestSendService}.cs
src/backend/Infrastructures/Templates/{MimeKitTemplateHtmlInspector,PostgresTemplateStore}.cs
src/backend/Infrastructures/Email/{PostgresEmailOutboxStore,PostgresTemplateSendStore}.cs
src/backend/Infrastructures/Administration/{AdministrationMigration<next>,TenantDatabase,RuntimeDatabaseGuard,PostgresAdministratorStore}.cs
src/backend/Applications/Email/{TemplateEndpoints,EmailTemplatesConfiguration,PublicEmailEndpoints,PublicEmailApiConfiguration,openapi/email-v1.json}
src/backend/Applications/{Program.cs,Administration/RestoredDatabaseVerification.cs}
src/frontend/{TemplatePanel.tsx,TemplateEditor.tsx,api.ts,App.tsx,PortalNavigation.tsx,i18n.ts}
src/frontend/tests/{templates,template-preview}.spec.ts
tests/backend/Domains.Tests/ · tests/backend/Applications.Tests/
deploy/ · tools/containers/ · infra/azure/network/ · docs/ · adr/
```

**Structure Decision**: Extend existing projects; no new project or package.

## Phases

MVP: 1 baseline and ADR → 2 engine → 3 HTML rules and text fallback → 4 storage and admin API → 5 send with template → 6 preview and portal → 7 test send → 8 unsubscribe link → 9 Azure and packaging → 10 acceptance.
Later: 11 locales → 12 higher HTML ceiling.

Prerequisites: feature 001 Phases 4 (Cc/Bcc/Reply-To) and 6 (OpenAPI) before phase 5 here (its HTML dispatch fix, Phase 3, is delivered in `c3c3442`); feature 002 Phase 5 (portal test send) before phase 7 here; feature 002 Phase 8 (unsubscribe, T037–T040) before phase 8 here, with its T038a–T039a completed inside that phase. Features 001 and 002 change the same enqueue function: each migration starts from the latest definition, and the template enqueue function changes with it.

## Risks and Rollback

- An escaping or position-analysis defect would let caller data become markup: hostile corpus, independent parse of rendered output in tests, no raw output.
- The tokenizer and mail clients may parse malformed author HTML differently: ambiguous positions are rejected.
- Function and grant changes require an offline upgrade, grants and restart together; enabling templates adds three grants, and startup fails if flag and grants disagree.
- Rollback: set `EmailTemplates:Enabled=false`, revoke the three grants and restart. Accepted messages still dispatch. Templated replay is refused while disabled. Do not drop tables or columns.
- A database restore keeps templates and outbox consistent; no other store is involved.

## Complexity Tracking

| Exception | Reason | Simpler alternative rejected because |
|---|---|---|
| In-house template engine | Strict, bounded, position-aware behavior. | Libraries add language surface and still need the same guards. |
| Second fingerprint column | Replay must ignore template changes while the worker verifies stored content. | One fingerprint would break either the integrity check or retries after publish. |
