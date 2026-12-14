# ADR 0134 — Authenticated relay envelope acceptance

Status: accepted (#162, parent #5).

Private explicit bounded JSON configuration and controlled envelope, verified TLS 1.2+, require plaintext MAIL denial for STARTTLS, anonymous MAIL/RCPT rejection then same authenticated envelope acceptance. No DATA or message transfer; RSET only. No secret output or plaintext auth fallback. Generic failure and synthetic protocol tests. Operator-run point-in-time control, not universal open-relay proof or production provisioning.
