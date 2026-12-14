# ADR 0159 — Domain publication diagnostics

Issue #188, parent #6. Explicit per-domain POST with fresh CSRF and no caller-provided DNS owner. Validate bounded SPF/DMARC publication statuses, optional policy/alignment/test tags and exact returned domain identity. Show observation timestamp and invalidate results on domain reload. Publication is not authentication, effective DMARC policy, or dispatch eligibility. No background query, automatic retry or persistent storage. Synthetic tests pending; actual resolver and browser acceptance remain separate.
