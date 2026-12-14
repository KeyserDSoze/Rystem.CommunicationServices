# ADR 0248 — Strict deployment readiness JSON

Issue #277. Use a single exact UTF-8 boolean-object contract for operational HTTPS and isolated App Service readiness. Reject duplicate members, numeric boolean aliases, extra keys, invalid encoding and malformed or excessively nested input; keep bounded GET-only requests and generic refusal diagnostics. No change to TLS trust, routing, authentication or runtime deployment. Synthetic regression tests prepared; no tests, cloud operations or tag executed.
