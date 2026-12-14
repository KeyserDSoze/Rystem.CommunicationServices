# ADR 0140 — Offline restored database capability verification

Status: accepted (#169, parent #10; relates #5).

Single explicit application argument, branch before initialization and host start. Reject conflicting initial password/development/initialization settings, use existing restricted runtime, tenant, schema and bootstrap checks and selected optional capability guards. Generic aggregate output, cooperative deadline, no migration, HTTP, worker or socket start. Existing PostgreSQL restricted-role test exercises the verifier. No restore, data or cryptographic recovery claim.
