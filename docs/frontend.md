# Administrative portal foundation

Issue #176, ADR 0147. Expo SDK 56, React Native Web, Tamagui and i18next EN/IT. Initial responsive session console, light/dark switch, platform or organization login, first-access password replacement and logout. Uses only relative same-origin /api/admin/auth routes, browser-managed HttpOnly cookies and fresh CSRF token for every POST. Never persists passwords, credentials or session tokens; no bearer key or raw backend error display. The backend remains the authorization boundary. Passwords clear after submission; after password replacement require sign-in again.

Run from src/frontend with Node 22: npm install, npm run typecheck, npm run build, npm test (install Playwright Chromium first). The Playwright suite uses intercepted synthetic HTTP responses; it is not acceptance against the real backend. Do not serve the application on a public origin yet. Static export requires same-origin HTTPS and a dedicated trusted administrative ingress; the existing public email NGINX edge intentionally denies admin routes. No CORS or public API changes. Native app authentication, installable PWA/service worker, domain/sender/key management, real browser/backend acceptance, reviewed npm lockfile and deployment integration are pending. CI produces a candidate lockfile for review; do not treat unlocked transitive dependencies as release-ready.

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
