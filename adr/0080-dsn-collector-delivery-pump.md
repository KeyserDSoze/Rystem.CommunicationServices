# ADR 0080 — Supervised bounded DSN delivery pump

Status: accepted (#108, parent #5).

CI 48266709365 validated #107. Add an explicitly invoked collector-side delivery pump to the existing Linux pipeline. One delivery owner per pipeline, including single-cycle calls; concurrent delivery calls fail rather than enqueue behind an active pump. Staging remains possible through the existing spool gate. Start immediately, then wait a fixed configurable 1–30 seconds after each completed cycle, including idle, applied, deferred and quarantined; no catch-up burst. The spool remains the authority for due times, attempt budget, packet freshness and applied-only deletion. The pump does not re-attest, delete source evidence, or remove quarantine.

Cancellation propagates to the caller, including cancellation during delay or delivery. Unexpected spool errors propagate without an automatic restart or retry loop. The supervisor must await termination before disposing the pipeline and decide whether a fault requires operator review. No logging of raw evidence, no public registration, executable daemon or production source acquisition.

Tests exercise idle-to-staging, exclusive delivery ownership, missing socket, expiry quarantine, authenticated socket application, cancellation/restart and fail-stop on invalid spool contents. No schema change or deployment readiness claim.
