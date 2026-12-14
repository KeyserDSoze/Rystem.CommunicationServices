# ADR 0136 — Aggregate public API operational telemetry

Status: accepted (#165, parent #5).

Instrument the local request budget with count, active and elapsed instruments and fixed operation/outcome tags only. No request-derived or exception details, no public metrics route. Unexpected dependency/operation failure maps to generic no-store 503; client cancellation propagates. Slot release remains in finally, committed work may survive a failure. Unit tests inspect MeterListener measurements and failure redaction. Operator must configure secured collection independently.
