# ADR 0161 — Role-aware administrative navigation

Issue #190, parent #6. Dedicated overview and in-memory role-specific sections, without tenant selection in URLs or local storage. Inactive panels unmount to discard local forms, results and disclosed credentials. Navigation is blocked during an operation. Changing session identity/role resets to overview. The backend remains the authorization boundary. Update synthetic scenarios to navigate explicitly; no production readiness claim.
