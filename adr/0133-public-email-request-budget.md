# ADR 0133 — Local public email request work bound

Status: accepted (#161, parent #5).

Nonwaiting singleton semaphore 32 slots shared by public submission/status. Cooperative linked 20-second deadline; overload or local deadline yields redacted no-store 503 with Retry-After. Release only when work exits; cancellation is not a transaction rollback guarantee. Client cancellation propagates; durable admission, sender fence, atomic enqueue and idempotency remain unchanged. Unit tests cover saturation, deadline, client cancellation, error and release. No global limit or deployment change.
