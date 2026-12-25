# Feature Specification: Email templates

**Feature Directory**: `specs/011-email-templates`
**Created**: 2026-12-24
**Status**: Draft. Nothing in this specification is implemented.
**Input**: Product owner MVP direction of 2026-12-24 (admin portal to configure domains, DNS and the rest of the service; REST APIs sending from several configurable sender addresses **and email templates**; mail that recipients treat as legitimate; MVP on Azure) and repository evidence

Items marked **Proposed default (review)** keep work unblocked. They are implementable as written, can be changed by the product owner and are collected under [Proposed Defaults](#proposed-defaults-review).

## Release Scope

| Scope | Release | Stories |
| --- | --- | --- |
| Template authoring, versions, draft/publish (admin API and portal) | **MVP** | 011-US-01 |
| Send by `templateId` and `variables` | **MVP** | 011-US-02 |
| Preview and test send | **MVP** | 011-US-03 |
| Restrict senders and API keys per template | **MVP** | 011-US-04 |
| Unsubscribe link in a template (with feature 002) | **MVP** | 011-US-02 |
| Locales | Later | 011-US-05 |
| Rendered HTML above 32 KiB | Later | 011-US-06 |

## User Scenarios & Testing

### User Story 1 — Manage versioned templates (Priority: P1, MVP) [011-US-01]

As a tenant administrator, I want to write a subject, HTML and text once, work on a draft and publish it as a version, so applications send consistent mail and I can change wording without redeploying them.

**Why this priority**: Nothing can be sent by template before templates exist.
**Independent Test**: In the portal create a template, save a draft, publish it, publish a second version, re-activate the first, retire and archive; verify over HTTP that another tenant sees none of it and published content never changes.

**Acceptance Scenarios**

1. **[011-AC-01] Given** a draft with a subject and an HTML or text part, **when** it is published, **then** it becomes the next immutable version and the current version of the template.
2. **[011-AC-02] Given** a published version, **when** anyone tries to change its content, **then** it is refused; editing starts a new draft.
3. **[011-AC-03] Given** a draft with a syntax error or a variable in a forbidden HTML position, **when** it is saved, **then** it is rejected with part, line, column and reason, and the stored draft is unchanged.
4. **[011-AC-04] Given** an HTML version with no text part, **when** it is published, **then** a text part is derived, stored, marked as generated and shown in preview.
5. **[011-AC-05] Given** two administrators editing the same draft, **when** the second saves with an old revision, **then** it gets a conflict and nothing is overwritten.
6. **[011-AC-06] Given** an earlier published version, **when** it is activated, **then** sends without a version use it from then on; accepted messages do not change.

### User Story 2 — Send with a template (Priority: P1, MVP) [011-US-02]

As a tenant application, I want to send `templateId` and `variables` instead of subject and bodies, so the message content is managed by the tenant.

**Why this priority**: This is the send capability the product owner asked for.
**Independent Test**: Send through the public API with a published template, run the dispatcher against a synthetic TLS relay, verify rendered headers and parts and DKIM; publish a new version and replay the same key.

**Acceptance Scenarios**

1. **[011-AC-07] Given** a permitted sender and published template, **when** valid variables are sent, **then** the message is accepted and subject, HTML and text are rendered and stored at acceptance.
2. **[011-AC-08] Given** an accepted message, **when** the template is edited, re-published, retired or archived, **then** the queued message is sent exactly as rendered at acceptance.
3. **[011-AC-09] Given** an accepted templated request, **when** the identical request is replayed with the same idempotency key, **then** the original message ID and template version are returned, even if the current version changed or the template is no longer usable.
4. **[011-AC-10] Given** a used key, **when** template, requested version, variables, sender or recipients differ, or an inline request reuses it, **then** the API returns `idempotency_conflict`.
5. **[011-AC-11] Given** a variable used in the output is missing, **when** sending, **then** the API returns `missing_template_variable` naming the variable and nothing is enqueued.
6. **[011-AC-12] Given** a subject variable containing CR, LF or another control character, **when** sending, **then** it is rejected and nothing is enqueued.
7. **[011-AC-13] Given** a variable containing markup, **when** rendered into HTML, **then** it appears as text; a variable URL that is not `https`, `http` or `mailto` is rejected.
8. **[011-AC-14] Given** `templateId` together with `subject`, `textBody` or `htmlBody`, **when** submitted, **then** the request is rejected.
9. **[011-AC-15] Given** an unknown, foreign, archived, unpublished, retired or not permitted template or version, **when** submitted, **then** the only answer is `template_unavailable`.
10. **[011-AC-25] Given** a template showing `{{@unsubscribeUrl}}`, **when** it is sent with hosted unsubscribe, **then** the link in the body and the one in `List-Unsubscribe` carry the same token, and a replay creates no new one.
11. **[011-AC-26] Given** such a template, **when** it is sent without `unsubscribe`, **then** an unconditional link is `missing_template_variable` and a `{{#if @unsubscribeUrl}}` block is omitted.

### User Story 3 — Preview and test send (Priority: P1, MVP) [011-US-03]

As a tenant administrator, I want to preview a version with sample values and send it to one address, so I can check it before applications use it.

**Why this priority**: Publishing untested mail damages recipients' trust and sender reputation.
**Independent Test**: In the portal preview a draft with sample variables, then test-send it from a chosen sender to a synthetic relay, with no API key.

**Acceptance Scenarios**

1. **[011-AC-16] Given** a saved draft or published version, **when** previewed, **then** rendered subject, HTML, text and warnings are shown and nothing is enqueued.
2. **[011-AC-17] Given** a preview, **when** the HTML is displayed, **then** it runs in a sandbox with no script, no same-origin access and no remote requests.
3. **[011-AC-18] Given** an enabled sender that may use the template, **when** a tenant administrator sends a test to one address, **then** no API key is involved, the same suppression, quota, DKIM and dispatch path applies, and the message is marked as a portal test and visible in the portal.
4. **[011-AC-19] Given** a repeated test request with the same request identifier, **when** submitted, **then** only one message exists.

### User Story 4 — Control who may use a template (Priority: P1, MVP) [011-US-04]

As a tenant administrator, I want to limit a template to chosen sender addresses and API keys, so for example only the billing application sends the invoice template.

**Why this priority**: Required by the product direction of several senders and several applications.
**Independent Test**: Restrict a template to one sender and one key; verify the other combinations are refused, and the rotated replacement of the allowed key still works.

**Acceptance Scenarios**

1. **[011-AC-20] Given** a template limited to selected senders, **when** another sender is used, **then** `template_unavailable`.
2. **[011-AC-21] Given** a template limited to selected keys, **when** another key is used, **then** `template_unavailable`; a key produced by rotating an allowed key is allowed.
3. **[011-AC-22] Given** a restriction added after acceptance, **when** the worker dispatches, **then** the accepted message is unaffected.

### User Story 5 — Localized content (Priority: P3, Later) [011-US-05]

As a tenant application, I want to request a locale, so recipients read their language.

**Why this priority**: Optional; the MVP can use one template per language.
**Independent Test**: Publish default, `it` and `it-CH` content and request `it-CH`, `it-IT` and `fr`.

**Acceptance Scenarios**

1. **[011-AC-23] Given** a version with locales, **when** a locale is requested, **then** the exact locale, else the language, else the default content is used, and the response names the locale used.

### User Story 6 — Larger HTML templates (Priority: P3, Later) [011-US-06]

As a tenant administrator, I want HTML up to 100 KiB, so designs produced by email editors fit.

**Why this priority**: Only needed if 32 KiB proves too small.
**Independent Test**: Render a 100 KiB HTML part, dispatch it and verify DKIM.

**Acceptance Scenarios**

1. **[011-AC-24] Given** the higher ceiling is enabled, **when** a template renders 100 KiB of HTML, **then** it is delivered intact; inline submissions keep the 32 KiB limit.

### Edge Cases

- Unclosed, crossed or too deeply nested blocks; `{{{`; unknown tag; empty name; `else` outside `if`.
- Variables: duplicate keys, non-integer or unsafe numbers, invalid Unicode, too deep, too many, too long, object or list where text is expected, null.
- Rendered subject blank or above 200 bytes; rendered part empty or above its limit; loop that would exceed the iteration or output bound.
- Placeholder in a tag name, attribute name, unquoted value, event handler, `style`, `script` or HTML comment.
- Version retired or template archived between rendering and enqueue; two first requests with one key racing across a publish.
- Sender deleted from the allow-list, API key rotated or revoked, tenant suspended.
- Replay after payload purge (30 days) and after message deletion (90 days).
- Capability disabled, database grants missing, or preview of a generated text part containing links.

## Template Language

A deliberately small, logic-less subset in Mustache style. There are no expressions, comparisons, functions, helpers, filters, includes, partials, assignments, raw (unescaped) output or access to anything except the supplied variables.

| Syntax | Meaning |
| --- | --- |
| `{{name}}`, `{{customer.name}}` | Insert a value, escaped for its position. |
| `{{#if path}} … {{else}} … {{/if}}` | Include a block when the value is truthy. `{{else}}` is optional. |
| `{{#each path}} … {{/each}}` | Repeat for each list item. |
| `{{this}}`, `{{this.price}}`, `{{price}}` | Current item inside `each`. |
| `{{@root.currency}}` | Root value from inside `each`. Names are never looked up in parent scopes implicitly. |
| `{{@unsubscribeUrl}}`, `{{#if @unsubscribeUrl}}` | System value: the message's unsubscribe link, present only when the request has `unsubscribe`. Usable anywhere, including inside `each`; not in the subject. |
| `{{! note }}` | Comment, removed. |
| `\{{` | Literal `{{`. |

Name segments match `[A-Za-z_][A-Za-z0-9_]{0,63}`; a path has at most 8 segments. Caller variables cannot start with `@`, so they cannot supply or override system values.

- **Values**: string, boolean, integer within ±(2^53−1), null, list, object. Decimals, money and dates are passed as already formatted strings, so no server culture or time zone affects a message. **Proposed default (review).**
- **Output**: strings and integers (invariant digits) only. Boolean, list or object at an output position is `invalid_template_variable`.
- **Truthiness**: `false`, `null`, missing, empty string and empty list are false; everything else is true.
- **Missing variable**: strict. A missing or `null` value at an output position, or a missing or `null` list in `each`, is `missing_template_variable`. Optional content is written with `{{#if}}`. Unused supplied variables are ignored. **Proposed default (review).**

### Escaping and injection rules

- **HTML part**: every value is HTML-escaped (`& < > " '`). There is no way to insert markup from a variable.
- Placeholders are allowed only in element text and in **quoted** attribute values. They are rejected at save time in tag or attribute names, unquoted values, comments, `script`, `style` and other raw-text elements, `on*`, `style`, `srcdoc` and `srcset` attributes, and `meta` elements. Outlook conditional comments therefore cannot contain placeholders. **Proposed default (review).**
- **URL attributes** (`href`, `src`, `action`, `formaction`, `background`, `poster`, `cite`, `xlink:href`): blocks are not allowed inside the value. A value containing placeholders must either start with a placeholder, whose value must be an absolute `https`, `http` or `mailto` URL without whitespace, or start with the literal `https://`, `http://` or `mailto:`, after which values are percent-encoded as URL components (`@` is left unencoded only for `mailto:`).
- **Text part**: values are inserted unchanged apart from CRLF→LF; control characters other than newline and tab are rejected.
- **Subject**: values containing any control character (including CR, LF, tab), U+2028, U+2029 or a bidirectional override or isolate character are rejected, never stripped. No template or variable can set a header; only the subject is header content and it is encoded by MimeKit. **Proposed default (review)** for the bidirectional characters.

## Send Contract

`POST /api/email/messages` gains:

| Member | Rule |
| --- | --- |
| `templateId` | UUID. Selects the template form of the request. |
| `templateVersion` | Optional integer ≥ 1. Omitted means the current version at first acceptance. |
| `variables` | Optional object; omitted means `{}`. Allowed only with `templateId`. |
| `locale` | Later (011-US-05). Rejected as an unknown member until then. |
| `unsubscribe` | Feature 002's option, with the same rules (`hosted` needs exactly one recipient and no Cc or Bcc). A template shows the link with `{{@unsubscribeUrl}}` (see [Unsubscribe link](#unsubscribe-link)). |

With `templateId`, `subject`, `textBody` and `htmlBody` must be absent or null. `senderId`, `from`, `recipients`, `Idempotency-Key`, and the Cc, Bcc and Reply-To members of feature 001 are unchanged. A message is rendered once: all its recipients receive the same content; per-recipient personalization uses one request per recipient.

202 returns `messageId`, `duplicate` and, for templated requests only, `templateVersion`. The status route is unchanged. **Proposed default (review).**

| HTTP | `code` | Meaning |
| --- | --- | --- |
| 400 | none | Malformed request, mixed inline and template members (as today). |
| 400 | `invalid_template_variables` | Variables break shape or bounds. |
| 400 | `missing_template_variable`, `invalid_template_variable` | With `variable` (name path only, never a value). |
| 400 | `template_rendered_too_large`, `template_rendered_empty`, `invalid_rendered_subject` | The rendered result breaks the message contract. |
| 403 | `template_unavailable` | Unknown, foreign, archived, unpublished, retired or not permitted template or version, or templates disabled. |
| 400 | `invalid_unsubscribe` | Feature 002's option is invalid. |
| 409 | `idempotency_conflict`, `recipient_suppressed` | As today. |
| 409 | `recipient_unsubscribed` | Feature 002: the request has `unsubscribe` and a recipient has unsubscribed. Nothing is enqueued. |

Sender authorization is checked first and fails as today. Other send errors of features 001 and 002 (for example `transport_not_configured` and `sender_domain_not_ready`) apply unchanged.

### Unsubscribe link

Feature [002](../002-tenant-delivery/spec.md) owns the `unsubscribe` option, the `List-Unsubscribe` and `List-Unsubscribe-Post` headers, their signing, the hosted page and the record of who unsubscribed (002-FR-043, 002-FR-044). This feature only lets a template show the link with `{{@unsubscribeUrl}}`:

| Request | Value |
| --- | --- |
| `unsubscribe.mode: "hosted"` | The hosted URL of this message, the same as in the header. Opening it shows a confirmation page and changes nothing. |
| `unsubscribe.mode: "custom"` | The caller's `url`; with only `mailto`, the `mailto:` URI used in the header. |
| No `unsubscribe` | Missing: an output position is `missing_template_variable`; `{{#if}}` is false. |

The headers never depend on the template: they are added whether or not it shows the link. A template meant for subscription mail should show it unconditionally, so a send without `unsubscribe` fails instead of going out without a link. Replay is checked first; only a new request gets a hosted token, which feature 002 issues before rendering and stores with the message only if it is accepted ([send flow](plan.md#send-flow)). Preview and test send create no token and send no unsubscribe headers; they show the inert `https://unsubscribe.invalid/preview`. **Proposed default (review).**

### Idempotency, fingerprint and frozen content

- The rendered subject, HTML and text are stored in the outbox at acceptance. The worker never reads a template. Variables are not persisted.
- A templated request has a **request fingerprint** over what the caller sent: sender, from, address lists and roles, template ID, requested version (or "omitted"), requested locale, canonical variables, when feature 001 adds them attachment descriptor digests, and the `unsubscribe` option. It does **not** cover the rendered output or the hosted token. The exact encoding is in the [plan](plan.md#request-fingerprint).
- It is a namespace of its own, outside feature 001's [content fingerprint sequence](../001-outbound-content/spec.md#idempotency-fingerprint-versions): `rystem.email.template-request.v1` without `unsubscribe`, `rystem.email.template-request.v2` with it. The content fingerprint of a templated message follows that sequence (v1–v3, or v5 with `unsubscribe`), applied to the rendered content.
- **Replay is decided before the template is read or rendered.** Same key and same request returns the original message and version, whatever happened to the template since. It still requires current sender authorization, as today.
- Changing variables, recipients or the template under one key is a conflict. So is adding or removing `templateVersion`, even if it names the version that was used. A caller that must pin content passes `templateVersion`.
- A templated and an inline request never match each other under one key, even if the content is identical.
- Variable object member order does not matter; list order does.
- After payload purge the request fingerprint is still compared. After the message row is deleted (90 days) the key is new and renders the then current version.

## Limits

| Item | Limit |
| --- | --- |
| Templates per tenant | 100 not archived, 1,000 total |
| Versions per template | 100 |
| Template name | 1–80 characters, same rule as sender group names |
| Source: subject / HTML / text | 500 / 49,152 / 32,768 bytes UTF-8 |
| Source nodes per part; block nesting | 2,000; 4 |
| Loop iterations per rendered part | 1,000 |
| Variables: container depth; values; list or object size | 4 (the `variables` object is 1); 500; 100 |
| Variables: one string; all keys and strings | 8 KiB; 32 KiB |
| Sample variables stored with a version | 16 KiB |
| Senders / API keys in a template restriction | 100 / 100 |
| Public request | 64 KiB (unchanged) |
| Rendered subject | 200 bytes, not blank (unchanged) |
| Rendered HTML / text | 32 KiB each, after CRLF normalization (unchanged) |

Rendering stops as soon as a bound is exceeded. The source HTML limit is higher than the rendered limit because conditional blocks may be dropped.

**Ceiling.** The MVP keeps the existing 32 KiB per part so templated and inline messages share one contract, database constraint and 128 KiB MIME bound. Exported marketing-style HTML often exceeds 32 KiB; 011-US-06 proposes 102,400 bytes for template-rendered HTML only, which also needs a larger MIME bound. **Proposed default (review).**

## Requirements

### Functional Requirements

- **011-FR-001**: Templates MUST be tenant scoped, derived from the authenticated context, isolated by row level security and managed only through authenticated, CSRF-protected admin routes and the portal.
- **011-FR-002**: A template MUST have at most one editable draft and numbered immutable published versions; numbers are never reused. A published version can be activated (made current) or retired; the current version cannot be retired without activating another. Templates are archived, not deleted.
- **011-FR-003**: Draft, publish, activate, retire, restriction and archive changes MUST use optimistic concurrency and be audited without content or variable values.
- **011-FR-004**: A version MUST contain a subject and a text part and/or HTML part; every published HTML version MUST also have a text part, written by the author or derived at publish.
- **011-FR-005**: The engine MUST be logic-less, evaluate only supplied data, never execute code or load files or URLs, and enforce every bound in [Limits](#limits).
- **011-FR-006**: Escaping and position rules MUST follow [Escaping and injection rules](#escaping-and-injection-rules); invalid positions fail at save, invalid values fail the request.
- **011-FR-007**: The send API MUST accept the template form as an alternative to inline content and reject mixtures.
- **011-FR-008**: Content MUST be rendered once, before durable enqueue, stored as ordinary message content and never re-rendered.
- **011-FR-009**: Idempotency MUST use the request fingerprint and decide replay before reading the template.
- **011-FR-010**: Enqueue MUST re-check under the tenant lock that the template is not archived, the version is published and not retired, and sender and key are permitted.
- **011-FR-011**: A rendered message MUST satisfy the existing submission contract; an HTML template MUST NOT produce an empty text or HTML part.
- **011-FR-012**: Each template MUST state whether all or only selected senders, and all or only selected API keys, may use it. This only narrows the key's existing sender grants. Rotation MUST preserve the permission. **Proposed default (review)**: both `all`.
- **011-FR-013**: Preview MUST render a saved draft or published version with supplied variables without enqueueing, and the portal MUST show HTML only in a sandbox that blocks script, same-origin access and remote loading.
- **011-FR-014**: Test send MUST follow feature 002's portal test send (002-FR-046): authorized by the tenant administrator identity, from a selected sender, without an API key, to one recipient, through the same suppression, quota, rate limit, signing and dispatch path, audited, marked as a test. Of the template's restrictions only the sender one applies. The current draft is allowed.
- **011-FR-015**: Publishing and preview MUST report non-blocking deliverability warnings: script, form, frame or object elements, `http` links or images, generated text part, and output close to a limit.
- **011-FR-016**: Variables, rendered content, template content, sample values and addresses MUST NOT appear in logs, metrics or audit records. Variables MUST NOT be persisted.
- **011-FR-017**: Templates MUST be disabled by default (`EmailTemplates:Enabled`); Database capabilities follow exact restricted grants.
- **011-FR-018**: Requests without `templateId` MUST behave exactly as before, including fingerprints.
- **011-FR-019**: The public API description (feature 001) MUST include the template members and codes.
- **011-FR-020** (Later): A version MAY hold complete content per locale besides the default, resolved exact → language → default.
- **011-FR-021** (Later): The rendered HTML ceiling for templated messages MAY be raised to 102,400 bytes.
- **011-FR-022**: A template MUST be able to show the unsubscribe link of feature 002 through a system value that callers cannot supply; the link and headers of one message MUST agree.

### Key Entities

- **Template**: Tenant-owned ID, name, current version, sender and key scope, archived flag, revision.
- **Template version**: Number, state `draft`/`published`/`retired`, revision, sample variables, publication time and actor.
- **Template content**: Per version and locale (default only in the MVP): subject, HTML, text, generated-text flag.
- **Template restriction**: Permitted sender IDs and API key IDs.
- **Templated outbox message**: The existing message with rendered content plus template ID, version, locale and request fingerprint.

## Success Criteria

- **011-SC-001**: A template published in the portal is sent through the public API as `multipart/alternative` with independently verified DKIM.
- **011-SC-002**: Replay tests across publish, retire, archive and concurrent first requests produce exactly one message per key.
- **011-SC-003**: A corpus of hostile variables and templates (markup, attribute breakout, `javascript:` URLs, header injection, deep and large structures) produces no injected markup, scheme or header and no unbounded work.
- **011-SC-004**: Tenant isolation and log redaction tests pass for every new route and function.
- **011-SC-005** (external): Templated messages sent through the production relay with published SPF, DKIM and DMARC report authentication pass at two or more major providers, with inbox or spam placement recorded.

## Legitimacy and Bulk Mail

Templates help legitimacy by always providing a text alternative, keeping wording reviewed and tested, and keeping caller data out of markup and headers. They do not replace domain authentication and readiness (feature 002) or sender display names (feature 001).

Nothing about unsubscribing is added by default. Templates make bulk use easy, so bulk or subscription mail must send `unsubscribe` and show the link as described under [Unsubscribe link](#unsubscribe-link). `List-Unsubscribe` is in feature 002's MVP (002-US-05). If 002 moves hosted unsubscribe after the MVP (its open question 5), the matching part of this feature moves with it.

## Proposed Defaults (review)

| Topic | Default |
| --- | --- |
| Engine | In-house minimal engine ([plan](plan.md#engine-choice)). |
| Missing variable | Strict rejection; optional content through `{{#if}}`. |
| Numbers | Integers only; other formats passed as strings. |
| Raw HTML from variables | Not supported. |
| Placeholders in comments and `style` | Rejected. |
| Bidirectional controls in subject values | Rejected. |
| Rendered ceiling | 32 KiB per part in the MVP. |
| Template restriction default | All senders and all keys (still limited by key sender grants). |
| Restriction targets | Senders and keys; sender groups not supported. |
| Replay after template change | Returns the original message. |
| Status route | No template fields added. |
| Plain-text fallback | Derived once at publish, not at send. |
| Test send | One recipient, content unmodified, any address, counts against normal quotas and feature 002's test rate limit (10 per hour per tenant). |
| Unsubscribe link in preview and test send | Inert placeholder, no token, no headers. |
| Draft validation | A draft that does not compile cannot be saved. |

## Open Questions for the Product Owner

1. Is 32 KiB HTML enough for the first templates, or must 011-US-06 move into the MVP?
2. Should an API key be restrictable to templates only (no inline content), to limit damage from a leaked key?
3. Should a new template be usable by nobody until senders and keys are chosen?
4. Should test recipients be limited to a tenant allow-list?
5. Are Outlook conditional comments with variables needed?
6. How long are archived template contents kept, and how are they erased?

## Assumptions and Boundaries

- Depends on feature 001: Cc/Bcc/Reply-To, display names, the OpenAPI description and the fingerprint sequence. The HTML dispatch fix is delivered (`c3c3442`; CI and Postfix lab evidence pending in 001 T026a).
- Depends on feature 002: the `unsubscribe` option and headers, the hosted link and its persistence with the message (002 tasks T037–T040, and T038a–T039a for templated send), and the portal test send (002 tasks T023–T025). Its transport selection, readiness checks and delivery units apply to templated mail unchanged.
- Sample variables are stored tenant data; the portal tells administrators to use synthetic values.
- Out of scope: visual or drag-and-drop editor, MJML, CSS inlining, image hosting, inline images, per-template attachments, partials and layouts, SMTP submission of templates (feature 009), campaigns, scheduling, recipient lists, open and click tracking, template import/export.
- Administrators of the tenant are trusted to write markup; the engine protects against caller data, not against the author's own static content.

## Existing Behavior and Gap

- No template concept exists. `src/backend/Applications/Email/PublicEmailEndpoints.cs` accepts only `senderId`, `from`, `recipients`, `subject`, `textBody`, `htmlBody` and rejects unknown members; `docs/public-email-api.md` documents this.
- `src/backend/Domains/Email/EmailSubmission.cs` bounds subject to 200 bytes and each body to 32 KiB and computes the v1/v2 fingerprint over the content.
- `src/backend/Infrastructures/Email/PostgresOutboxWorkerStore.cs` rebuilds an `EmailSubmission` from stored content and fails the message if its fingerprint differs, so the stored `fingerprint` must stay a digest of the content.
- `rystem_api_key_outbox_enqueue` (`AdministrationMigration038.cs`) decides replay by fingerprint and stored content.
- `src/backend/Infrastructures/Email/MailKitEmailTransport.cs` (`MatchesEnvelope`) accepts the composer's plain, HTML and alternative shapes since `c3c3442`. It refuses extra headers, and `DkimMimeSigner` does not sign `List-Unsubscribe`; feature 002 changes both.
- `deploy/nginx/admin-nginx.conf` admits exact admin routes only and limits bodies to 64 KiB; Kestrel also limits to 64 KiB (`src/backend/Applications/Program.cs`).

## Verification

| Scenarios | Evidence |
| --- | --- |
| 011-AC-01–06 | Domain, persistence and HTTP tests; `src/frontend/tests/templates.spec.ts` |
| 011-AC-07–15 | Engine tests, template send HTTP tests, wire test with a TLS relay |
| 011-AC-16–19 | Preview/test-send HTTP tests; `src/frontend/tests/template-preview.spec.ts` |
| 011-AC-20–22 | Restriction and rotation tests |
| 011-AC-23–24 | Later-phase tests |
| 011-AC-25–26 | Renderer, template send and signed header tests |

See [plan](plan.md), [tasks](tasks.md) and [evidence matrix](../evidenze.md). New tests must be observed failing before the implementation is added.
