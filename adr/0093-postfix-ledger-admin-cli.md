# ADR 0093 — Offline Postfix ledger administration executable

Status: accepted (#121, parent #5; depends on #120/#119).

Provide a separate Linux console project PostfixLedgerAdmin referencing the existing infrastructure library, not the delivery host or web application. No ambient configuration, background service, public endpoint, privileged helper, source acquisition or signing. Require explicit absolute ledger directory and canonical configured return path. Commands inspect, hold and hold-batch only. Selectors are canonical lowercase 32-hex generation plus :binding or :bounce/:defer and explicit slot 0–2. Maximum 16 selections; no arbitrary paths or automatic selection.

Inspect emits allowlisted aggregate JSON by default; --private-selectors explicitly emits typed canonical selectors and uncertain sizes/states, never raw evidence, token, queue ID, digest or recipient. Treat selectors and operator arguments/output as private. Recovery emits only moved count. Failures use static redacted diagnostic, nonzero exit; no stack trace or echo. Reuse exclusive lock, validation, same-directory non-overwriting hold operations and retry semantics. Individual moves are not a batch transaction. Stop ledger owners first. No automatic deletion, retention, recovery, promotion or new filesystem trust guarantees.

Actual Linux apphost acceptance in CI verifies aggregate/private inspection, absence of payload/identifier leakage, no mutation on inspection/refusal, explicit single and batch hold/retry, malformed selectors/commands, permission refusal, cross-process lock exclusion and unknown-state refusal. Synthetic evidence only; no production deployment claim.
