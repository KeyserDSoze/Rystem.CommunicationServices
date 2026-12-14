# ADR 0131 — Optional restricted NGINX HTTPS edge

Status: accepted (#159, parent #5).

Reference non-root reverse proxy with frontend TLS and required upstream TLS certificate/name verification. Exact public route/method allowlist, no admin/readiness, overwrite forwarding IP, strip other forwarding/cookies, body/rate/connection/time bounds, no upstream retry, no request logs. Independent private network and explicit trusted backend peer required. Synthetic echo acceptance verifies header isolation, route restriction, body bound and upstream CA refusal. No production exposure, secret or automatic topology; validate actual application deployment separately.
