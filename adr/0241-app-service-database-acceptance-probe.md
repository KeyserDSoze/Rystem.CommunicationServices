# ADR 0241 — Explicit App Service acceptance modes

Issue #270. Require runtime_profile in reviewed App Service output, compare against explicit expected mode (HealthOnly default, DatabaseCheck opt-in). Legacy output must be re-exported. Distinguish readiness 503/false vs 200/true, require liveness and absent admin/email routes in both modes. GET only, standard TLS trust, no credentials. Response is limited evidence, not proof of actual profile or private network/role isolation. Synthetic regression cases, no real requests, tests or tag.
