# ADR 0161 — Role-aware administrative navigation

Amended 2026-12-24: the sections are a grouped sidebar beside the page (a menu below 900 pixels), with the account and sign-out in a header. Roles, unmounting, blocking during operations and the absence of URL or storage state are unchanged.

Issue #190, parent #6. Dedicated overview and in-memory role-specific sections, without tenant selection in URLs or local storage. Inactive panels unmount to discard local forms, results and disclosed credentials. Navigation is blocked during an operation. Changing session identity/role resets to overview. The backend remains the authorization boundary. Update synthetic scenarios to navigate explicitly; no production readiness claim.
