# ADR 0067 — Persisted hard-bounce non-release invariant

Status: accepted (#101, regression from #100).

CI 48042683250 exposed a metadata inconsistency: fresh hard suppression created by the schema 34 bounce function omitted release_allowed, inheriting the manual-entry true default introduced in schema 33. Scoped list and release functions already independently check source_message_id, so a hard suppression was not actually releasable through those functions. Manual-to-hard promotion and overflow reconciliation already set false.

Forward migration 37 repairs existing hard entries with release_allowed=true without changing revision, audit, address, source or creation time. Add a table CHECK requiring source_message_id IS NULL OR NOT release_allowed. Replace the existing bounce-record function in place to explicitly insert false for new hard suppression, retaining same signature, execute grants, tenant-first locking, overflow behavior and replay semantics. Do not edit historical migrations or relax the #100 assertion. Manual entries and their release defaults remain unchanged; no new roles or regrant required. Offline migration as usual.

Tests: existing hosted acceptance #100 verifies persisted false. Persistence regression asserts public metadata is nonreleasable, direct contradictory owner update fails CHECK, reconstructs the inconsistent legacy flag in isolated test schema and reruns the real migration to verify repair and unchanged revision. CI tracked in #101/#100. Collector work remains pending until regression is green.
