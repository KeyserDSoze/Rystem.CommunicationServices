# ADR 0153 — Tenant sender group administration

Issue #182; parent #6. Expose existing scoped sender-group routes in the bilingual portal. Use explicit sender selection, server-returned group versions for every change, and bounded pages. On conflict require a manual reload; never retry a stale mutation automatically. Remove existing members even if the corresponding sender is not on the current candidate page. The backend remains responsible for authorization and eligibility. Synthetic Playwright coverage does not replace real backend acceptance. No storage or deployment changes.
