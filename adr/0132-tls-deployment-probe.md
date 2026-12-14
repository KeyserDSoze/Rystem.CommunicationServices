# ADR 0132 — Read-only TLS deployment acceptance

Status: accepted (#160, parent #5).

Explicit HTTPS origins, normal certificate/hostname verification with optional separate CAs, no redirects/proxy/credentials. Verify private backend liveness and limited DB readiness; optional edge denies administrative and readiness routes and challenges one random-ID unauthenticated GET. Bounded response and socket timeout, generic aggregate output. No submission, SMTP, broad readiness or production changes. Synthetic TLS tests. Explicitly configure all NGINX temporary directories on writable private tmpfs.
