# ADR 0106 — Collector staging from exact retained Postfix evidence

Status: accepted (#134, parent #5; depends on #133).

Add a narrow explicit Linux collector method taking an existing owner-held PostfixGenerationLedger, independently verified identity/token/kind/slot, and DSN wire. Never select from report fields or infer latest slot. Internal ledger bridge holds its gate, performs one full validated inventory scan, denies any held/temporary uncertainty, resolves exact live binding and outcome, rereads and validates original and selected outcome, derives evidence using collector's own configured return-path parser, clears raw buffers. Retired, legacy, absent and mismatched selections cannot produce evidence. Malformed committed or interrupted retirement state fails closed. No cache or raw source exposure. Caller owns ledger lifetime; the gate is not held across asynchronous spool publication.

Use existing StageVerifiedAsync for exact report correlation, HMAC and bounded private spool. Preserve cancellation, capacity and acknowledgement semantics. No automatic re-attestation, deduplication by generation/slot, source deletion, production capture privileges or provenance proof. Explicit staging can be repeated by trusted owner; operational retry policy still required. Existing caller-supplied evidence APIs remain for prior verified capture sources; this is not a public signing endpoint.

Integration test uses two retained immutable slots and mismatched selection/token/kind/status/return path, temporary and held state, corrupted selected file, cancellation, capacity and exact authenticated report. Reopen spool and deliver through actual local authenticated intake while verifying unchanged retained evidence. No schema or runtime service registration change.
