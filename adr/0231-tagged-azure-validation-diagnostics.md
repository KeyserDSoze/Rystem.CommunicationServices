# ADR 0231 — Independent diagnostics in existing tagged Azure job

Issue #260, related #242. Existing offline Azure Python discovery already includes release/restore/identity tools. Run it before provider setup and continue the provider chain after an offline failure, conditioned on its own successful prerequisites and non-cancellation. All failures remain failures; no extra jobs, no continue-on-error, no trigger changes. Add a source-level guard for the canonical four workflow trigger blocks. No run or tag.
