# Administrative portal foundation

Issue #176, ADR 0147. Expo SDK 56, React Native Web, Tamagui and i18next EN/IT. Initial responsive session console, light/dark switch, platform or organization login, first-access password replacement and logout. Uses only relative same-origin /api/admin/auth routes, browser-managed HttpOnly cookies and fresh CSRF token for every POST. Never persists passwords, credentials or session tokens; no bearer key or raw backend error display. The backend remains the authorization boundary. Passwords clear after submission; after password replacement require sign-in again.

Run from src/frontend with Node 22: npm install, npm run typecheck, npm run build, npm test (install Playwright Chromium first). The Playwright suite uses intercepted synthetic HTTP responses; it is not acceptance against the real backend. Do not serve the application on a public origin yet. Static export requires same-origin HTTPS and a dedicated trusted administrative ingress; the existing public email NGINX edge intentionally denies admin routes. No CORS or public API changes. Native app authentication, installable PWA/service worker, domain/sender/key management, real browser/backend acceptance, reviewed npm lockfile and deployment integration are pending. CI produces a candidate lockfile for review; do not treat unlocked transitive dependencies as release-ready.

Specification 005: *Set up domain* opens the guided setup (`DomainSetupPanel.tsx`) with the record cards (`DnsRecordsPanel.tsx`); see the [tenant guide](dns-records.md). Steps are derived from server state and nothing is kept in the browser. Covered by `tests/dns.spec.ts` and `tests/domain-setup.spec.ts` with intercepted responses, and by `e2e/setup.spec.ts` against the real backend.

#178: tenant domain management, list up to 100, explicit registration, TXT instructions, verification and enable/disable. Same-origin fresh CSRF; no irreversible release. Synthetic acceptance pending.

#179: tenant sender list and creation, verified domain selection, enable/disable, cursor pagination. Backend remains authorization authority.

Sender display names: optional at creation, edited or removed per sender against its profile version; a conflict asks for a reload. Synthetic browser coverage in `tests/senders.spec.ts`.

#180: scoped API key metadata, bounded cursor pages, explicit revocation confirmation. No credential retrieval or issuance; no browser persistent storage.

#181: intercepted browser acceptance of tenant domain registration and DNS verification, sender creation, and explicit key revocation. Synthetic routes only; real backend acceptance remains pending.

#182: sender group list/create, explicit membership changes, enable/disable, server-returned expectedVersion and manual conflict reload. Synthetic coverage pending execution.

#183: explicit scoped key issuance and confirmed rotation, transient credential disclosure (dismissal, page hide, two-minute timeout), bounded metadata and grant validation, manual inspection after uncertain results. No automatic retry or persistent storage. Synthetic tests pending execution; actual backend browser acceptance remains required.

#184: recipient suppression listing and add, reason/revision-fenced manual release, protected hard-bounce entries, explicit hold reconciliation. Address cursor only in POST JSON, fresh CSRF, no retry/persistence. Synthetic acceptance pending.

#185: platform-only organization provisioning, UUID pages, explicit suspend/reactivate, temporary password confirmation and clearing, no impersonation. Synthetic browser coverage pending execution.

#186: current tenant settings and rename, administrator creation and confirmed status changes, protected last administrator, transient temporary passwords. Membership list has no server pagination; UI renders in bounded increments. Synthetic tests pending.

#187: current-tenant recent administrative audit, 50/100 event limits, validated tenant identity, bilingual known event labels and expandable identifiers. No export. Synthetic coverage pending.

#188: explicit SPF/DMARC publication diagnostics on claimed, enabled, verified domains. Publication-only scope, bounded status and policy summaries, no automatic query. Synthetic coverage pending.

#189: opt-in DKIM public lifecycle, pending generation, exact TXT and segment instructions, explicit verification, expected-active activation/rotation and irrevocable revocation confirmation. No private material or automatic retry; synthetic coverage pending.

#190: role-aware section navigation, overview, responsive width, inactive panels unmount and discard local state. Synthetic browser coverage adapted; validation pending.

#191: explicit and foreground/restored-page session revalidation, dashboard cleared on checking or failure; failed logout requires explicit retry. Browser lifecycle and local logout are not proof of server revocation. Synthetic coverage pending.

#192: online-only PWA manifest, generated icons, external registration and network-only root navigation worker added to npm run build. No API interception, CacheStorage, offline mode or queued writes. Installation UX across browsers and trusted HTTPS deployment remain unverified.

012 Phase 7 (ADR 0258): sign-in asks for the code in a second step; the password is held in memory only between the two steps and is dropped on success, cancel or when the page is hidden. Without a factor the portal shows only the setup screen: QR code drawn in the page (pinned `qrcode-generator`, no image request, no change to the Content Security Policy) and the text key. The key and recovery codes are never stored in the browser and are removed when the page is hidden; an administrator who switched to an authenticator app on the same device just enters the code. The account page replaces the authenticator and creates new recovery codes, and a colleague reset asks for the administrator's own code. Synthetic coverage in `tests/mfa.spec.ts`; no real authenticator app; the end-to-end run below computes the codes.

012 Phase 8: the platform administrator has every tenant section for its own organization, besides *Organizations*. The overview reads [send readiness](admin-api.md#send-readiness) and shows the [first-run steps](getting-started.md) as done, current or blocked, the items that need action with a link to their section, and, once a key can use a sender, a copyable example request with a key placeholder. It reads again on return to the overview or on *Check again* and stores nothing. The example is quoted for a POSIX shell. Synthetic coverage in `tests/onboarding.spec.ts`; no run against a real backend.

## Portal layout

Signed in, the portal has a header (product, account and role, sign-out; language, theme and session refresh), a grouped navigation and one page titled after its section. From 900 pixels the navigation is a sidebar; below that it is behind *Menu*, which closes on a choice or with Escape. Navigation buttons show the section name and keep the accessible name *… section*. Each level of action has one look (`ui.tsx`): primary, secondary, quiet and destructive. Fonts and assets are the system's and the page's own.

The domain setup starts with a summary: what is still missing and the one next action, which is the only setup button besides *Check again*. The DNS step says *To complete* while SPF or DMARC is not published, although sending is not blocked. Records with problems come first; a published record is collapsed. *Copied* returns to *Copy* after two seconds. Covered by `tests/shell.spec.ts`, `tests/dns.spec.ts` and `tests/domain-setup.spec.ts`.

## Attachments (001)

`AttachmentPolicyPanel.tsx` reads and changes the [attachment and scan policy](attachment-policy-administration.md). Sizes are shown in MB of 1,048,576 bytes; a value that is not edited is sent back with its exact number of bytes. The page says when the deployment has attachments off, or no scanner while the check is required. Nothing is kept in the browser. Tests: `tests/attachment-policy.spec.ts` (intercepted), and `e2e/attachments.spec.ts`, which uploads and sends files against the real backend of the local stack with a stand-in virus scanner.

## Development with live reload (012 Phase 2)

The portal calls `/api` on its own origin, so development needs one address for both. Start a local backend on `http://127.0.0.1:8081` ([administrator API](admin-api.md)), then in `src/frontend`:

```sh
npm run dev
```

and open `http://127.0.0.1:8090` (`RYSTEM_DEV_PORT` changes the port). `scripts/dev-server.mjs` sends `/api` to the backend and everything else, the reload WebSocket included, to Expo on port 8082. Both listen on loopback only, and requests naming another host or coming from another origin are refused. Stopping it stops Expo. `npm run test:dev` checks these rules. Without a restricted deployment behind it, only administration works; to send, use the [local stack](getting-started.md#try-it-on-your-machine).

## End-to-end tests (012 Phases 2 and 10)

`tools/e2e/run-portal-e2e.sh` runs `e2e/` (`playwright.e2e.config.ts`) in Chromium against the [local stack](getting-started.md#try-it-on-your-machine): the built portal behind the real edge configurations, the application in `Production` with its restricted database roles, a DNS stub and a mail capture requiring STARTTLS. No response is intercepted. The browser trusts only the run's edge key. The test reads the authenticator key through the portal and computes the codes, sends with the portal's example `curl` request, and verifies the captured DKIM signature with `dkimpy` against the published record.

It does not cover a real authenticator app, a real DNS provider or relay, browsers other than Chromium, Azure, or the portal sections outside the first-run journey.

## Templates (011 Phases 6 and 7)

`TemplatePanel.tsx` (list, versions, usage, request for applications, archive), `TemplateEditor.tsx` (source, example values, preview, test send) and `templateContent.ts` (value fields and preview document). The section is always listed; where templates are off the list answers 404 and the page says how to switch them on. The preview is an `iframe` with `sandbox=""` whose document starts with its own `default-src 'none'; style-src 'unsafe-inline'; img-src data:` policy; scripts, event attributes and remote images are also removed before. Nothing of a template is kept in the browser. Texts contain `{{…}}`, so i18next interpolates with `%{…}`. Tests: `tests/templates.spec.ts`, `tests/template-preview.spec.ts` (intercepted) and the templated part of `e2e/send.spec.ts` (real backend). See [email templates](email-templates.md#in-the-portal).
