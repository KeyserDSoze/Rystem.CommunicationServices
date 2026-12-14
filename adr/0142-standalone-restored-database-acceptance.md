# ADR 0142 — Standalone restored database acceptance

Status: accepted (#171, parent #10; relates #169 and #5).

CI explicitly supplies built application apphost. Existing isolated PostgreSQL production-role fixture executes actual verification process with selected restricted environment, checks aggregate response and generic rejection of owner, initialization conflict and mixed arguments. Bounded process lifetime, synthetic credentials, no backup restoration or production actions.
