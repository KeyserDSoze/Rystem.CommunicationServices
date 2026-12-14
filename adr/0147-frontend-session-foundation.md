# ADR 0147 — Administrative web session foundation

Status: accepted (#176, parent #6).

Expo/Tamagui static web foundation, EN/IT i18next, light/dark and responsive session flow. Same-origin HttpOnly cookie and fresh CSRF on every write, no persistent credentials, mandatory first-access password replacement and generic errors. Mocked Playwright controls and separate CI build. No public admin exposure, native authentication, PWA service worker or real backend acceptance. Initial dependency lockfile must be generated and reviewed before release.
