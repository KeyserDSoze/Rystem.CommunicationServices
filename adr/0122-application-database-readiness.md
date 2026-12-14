# ADR 0122 — Limited database readiness probe

Status: accepted (#150, parent #5).

Separate existing liveness from bounded runtime database readiness. Anonymous no-store GET /api/ready, no admin cookie lookup on probes. Health-only returns 503 without resolving database services; initialized mode reads existing restricted schema-version function using a linked three-second deadline and two-second command timeout. Only supported version yields 200. Redacted boolean response; client cancellation propagates, dependency failures return 503. No table access or new grants, no role validation bypass, no SMTP, DNS or full delivery readiness claim. Hosted tests cover initialized, mismatched schema and health-only paths.
