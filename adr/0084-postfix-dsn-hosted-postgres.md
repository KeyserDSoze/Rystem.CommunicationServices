# ADR 0084 — Actual lab DSN into hosted PostgreSQL intake

Status: accepted (#112, parent #5; depends on #111/#100).

Preserve existing synthetic hosted acceptance as a separate test. Run a second scenario under the real permanent Postfix lab filter, using the independently captured original identity and actual MIME. The isolated test owner bridges the original lab token into exactly one test outbox row after fenced handoff; the SMTP submission and database fixture are not yet one production transaction. No production token override or source trust inference. Real restricted PostgreSQL resolver, bounce, worker, enqueue and status roles and hosted socket remain unchanged.

Stage actual wire with independent lab outcome into the private spool, reject mismatched token, release staging ownership, launch the built standalone collector and require applied-only removal without quarantine. Verify actual scoped hard promotion after synthetic temporary evidence, replay monotonicity, durable suppression, queued handoff denial, other recipient and tenant unaffected, expiry and restricted role validation. The separate #111 test holds persistence before acknowledgement; #110 verifies signals. This test uses bounded process cleanup, not a new daemon or production capture. No schema or runtime changes; no full database-to-original-SMTP linkage claim.
