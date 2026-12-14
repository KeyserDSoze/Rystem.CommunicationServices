# ADR 0148 — Explicit aggregate OTLP metrics export

Status: accepted (#177, parent #10).

Opt-in hosted metrics-only provider with explicit HTTPS /v1/metrics, two authored meters, fixed resource attributes, no exemplars, traces, logs or default instrumentation. No ambient OTEL overrides, cookies, proxy or redirects; five-second export bound and 60-second interval. No collector deployment, credential provisioning or offline command export. Configuration unit tests; actual private collector/payload acceptance pending.
