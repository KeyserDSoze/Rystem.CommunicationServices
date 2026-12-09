# ADR 0082 — Process-level collector lifecycle acceptance

Status: accepted (#110, parent #5; depends on #109).

Run the built Linux apphost directly in the backend CI job, without rebuilding or invoking a shell wrapper around the process. Use only disposable mode-0700 directories, fresh synthetic mode-0600 credentials and partial-publication markers. A marker recovered to quarantine after exclusive spool acquisition witnesses startup; do not infer readiness from a fixed sleep or from a persistent lock filename.

Check cross-process lock exclusion, SIGTERM and SIGINT clean exits, restart with retention, invalid length/permissions/symlink credentials before spool ownership, and an unexpected runtime spool entry producing nonzero exit and static redacted diagnostic. Verify fault evidence remains and explicit operator repair is required before restart. Bound subprocess waits and kill/collect children before deleting test directories. No production credentials, public ingress, actual capture, live Postfix deployment or power-loss durability claim. This complements, not replaces, authenticated socket and PostgreSQL acceptance tests. CI tracked in #110.
