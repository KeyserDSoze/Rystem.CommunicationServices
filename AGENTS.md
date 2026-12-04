# Development rules
- Work on main; never force push. Read adr/ and docs/ before significant changes.
- DDD: Domains depends on no application or infrastructure; Business orchestrates domain rules; Infrastructures implements ports; Applications hosts REST.
- Test first (Red → Green → Refactor), xUnit backend and Playwright frontend. Record actual test evidence; do not close issues before green CI.
- Maintain issues and child tracking, ADRs and Markdown docs with code.
- Multi-tenant, deny by default, verified sender identities, no secrets or message payloads in logs. No production default credentials.
- Same-origin web UI and /api via NGINX; support Docker and Azure.
