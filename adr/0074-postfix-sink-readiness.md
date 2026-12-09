# ADR 0074 — Self-test and readiness for synthetic failure sink

Status: accepted (#104 correction).

CI 48190949349 passed compilation, ordinary backend tests, DNSSEC, prior delivery acceptance, and the deferred relay TLS/no-open-relay/positive-recipient checks. The internal Python probe exited nonzero; its stderr was hidden by the capture subprocess, so the exact cause cannot be established from the old logs. The minimal Python package is insufficient as a deployment contract for standard-library SMTP/server modules.

Install full python3. Add a standalone ephemeral loopback self-test before Docker setup and during image build, verifying SMTP greeting, exact synthetic sender, 450 4.2.0 recipient result, DATA rejection and rejection of other sender/recipient. No network beyond loopback. Before Postfix startup run bounded readiness probe against the actual sink; repeat prior to capture with subprocess stderr visible and synthetic-step diagnostics. Preserve TLS and original positive/negative recipient tests; fail closed if the sink cannot start. No external delivery, production code change, schema change or weakened acceptance. Actual deferred record capture/parser acceptance remains pending until full CI passes.
