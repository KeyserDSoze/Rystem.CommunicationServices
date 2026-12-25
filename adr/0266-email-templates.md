# ADR 0266 — Email templates

Status: accepted for specification 011 phases 1–7 and 9 (schema 57 to 59). Extends ADR 0253. The unsubscribe link and locales are not built.

## Context

An application could send only finished subjects and bodies. The tenant could not keep the wording of its mail, and each application had to escape its own data.

## Decision

**Our own logic-less engine.** Placeholders, `if`, `each`, comments and a literal `{{`. No expressions, helpers, partials, raw output or access to anything but the supplied values; caller JSON becomes an immutable value tree before the engine sees it. It reads its input once, uses no regular expressions and stops at the first bound it passes. No new package. Rejected: Scriban (a scripting language with resource-exhaustion advisories), Handlebars.Net (compiles tenant input to code), Fluid (much more language than needed; the fallback if helpers are ever required) and Stubble (unmaintained).

**A placeholder is admitted only where escaping is enough.** HTML is analyzed when a draft is saved: element text and quoted attribute values, never names, unquoted values, comments, `script`, `style` and other raw-text elements, `meta`, `base`, `link`, `object`, `embed`, event handlers, `style`, `srcdoc`, `srcset` and similar. URL attributes must start with the value itself, which then has to be an absolute `https`, `http` or `mailto` URL, or with one of those literal schemes, after which values are percent-encoded. A block may not cross positions. Nothing is ever stripped: an unsuitable value refuses the request.

**Two readings must agree.** A strict scanner of our own decides each position and MimeKit's tokenizer has to report the same one, because it differs from browsers on some malformed input. Disagreement is `ambiguous_markup`; `svg`, `math`, `plaintext`, CDATA and markup-like text in raw-text elements are `unsupported_markup` when the HTML has placeholders. This refuses some markup that would be safe.

**Rendered once, at acceptance.** The outbox holds the rendered subject, text and HTML, so the worker, composer, DKIM signing and transport are unchanged and a later template change does not change accepted mail. Variables are not stored or logged. An HTML version always has a text part, written by the author or derived at publish.

**Two fingerprints.** `fingerprint` and `fingerprint_version` keep meaning "digest of the stored content", which the worker checks. `request_fingerprint` (`rystem.email.template-request.v1`, encoding in the [plan](../specs/011-email-templates/plan.md#request-fingerprint)) covers what the caller sent and alone decides a templated replay, before any template is read. An inline request never matches a templated one.

**Versions.** One draft; published versions are numbered, immutable (also by trigger) and can be made current or retired. Templates are archived, not deleted. A template is open to all senders and API keys or to a chosen list, which only narrows the key's sender grants; a rotated key inherits the permission of the key it replaced.

**One database login, one indistinct refusal.** The enqueue login gets three `SECURITY DEFINER` functions (replay, read, enqueue) only when `EmailTemplates:Enabled`, and startup refuses any other set. The enqueue function checks template state and permission again under the organization lock and then calls the inline enqueue, so suppression, hold, capacity, quota and transport rules are the same. Unknown, foreign, archived, unpublished, retired and not permitted all answer `template_unavailable`. Rejected: a new database identity, which would need another managed identity on Azure.

**Test send** follows feature 002's portal test: authorized by the administrator, without a key, through the same acceptance path. The service renders the stored version, and schema 59's function checks under the organization lock that the version has not changed, applies only the template's sender restriction and stores the message with its HTML. A request identifier and fingerprint allow one message per attempt. The tenant role is granted the function whether or not templates are on; without the setting no route leads to it.

**Preview in the browser.** The server renders; the portal shows the HTML in an `iframe` with an empty `sandbox` and a document that begins with its own policy loading nothing but inline styles and `data:` images, after removing scripts, event attributes and remote images. The portal's own Content-Security-Policy is unchanged. Rejected: rendering in the browser (a second engine) and allowing remote images (they would report the administrator to the image host).

**Switching on stays explicit** (011-FR-017), now in one step per deployment: `email_templates` in the Azure installer settings, `RYSTEM_EMAIL_TEMPLATES` for Docker Compose. On Azure the application flag is part of the release (`app_release.email_templates`), not read from the setting directly, so running applications are not restarted with a flag their grants do not match yet.

## Consequences

Schema 57 adds six tenant tables with row-level security; 58 adds four nullable outbox columns and replaces the inline enqueue with the same signature; 59 adds one function. Upgrades are offline. Disabling templates needs the three grants removed and a restart; templated replays are then refused, accepted mail is still delivered. Administrators can write any static markup: the engine protects against caller data, not against the author. Rendered parts stay at 32 KiB.
