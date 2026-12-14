# ADR 0167 — Private administrative deployment probe

Issue #196, parent #7. Extend explicit verified HTTPS deployment acceptance with a distinct private admin origin. Bounded root/manifest/worker checks, no-store/security headers, anonymous admin denial, public/readiness route denial and raw path/query rejection. No cookies, credentials, redirects or writes; no bypass of normal rate limits. This proves neither browser functionality nor authenticated tenant isolation, and does not inspect worker implementation or all routes. Synthetic TLS fixtures pending execution.
