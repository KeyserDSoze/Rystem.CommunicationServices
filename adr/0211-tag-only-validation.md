# ADR 0211 — Explicit tag-only validation

Issue #242. Remove automatic branch/PR/scheduled/manual-dispatch triggers from all four GitHub Actions workflows. Reserve test-* for all test suites and psl-candidate-* for the optional dependency candidate refresh. Existing job bodies and permissions unchanged. Keep workflows enabled for deliberate tag pushes, do not disable repository Actions globally. Existing queued/running runs require separate cancellation. Older revisions retain their own workflow definitions. No validation tag published.
