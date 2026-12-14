# ADR 0246 — Explicit private App Service proxy candidate

Issue #275. Add mutually exclusive proxy_check to existing private acceptance site with exact platform hostname and finite private IPv4 peers. Match actual default hostname via postcondition; no guessed platform IP range, broad forwarding, new credentials or additional site. Preserve private endpoint, HTTPS-only platform and pull-only identity. Requires independently reviewed peer evidence; dynamic platform peers may block this topology. Mock fixtures prepared, no real plan/apply, tests or tag.
