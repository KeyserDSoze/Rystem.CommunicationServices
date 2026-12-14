# ADR 0146 — Aggregate worker telemetry

Status: accepted (#175, parent #10; relates #5).

Fixed worker/outcome labels on cycle count and duration, no payload, identifier, exception or arbitrary label. Instrument dispatch, retention, DNS and DSN intake loops; exclude poll delay, DSN wait includes socket wait. Cycle results are not delivery acknowledgements. Tests inspect MeterListener; no exporter or endpoint.
