# ADR 0118 — Hosted public API security acceptance

Status: accepted (#146, parent #5; depends on #145).

Exercise the real ASP.NET host with separately granted PostgreSQL capability roles in isolated schema. Default disabled; missing, owner or wrong-role configuration refuses startup. Direct HTTPS and bearer admission before body decoding; invalid JSON, duplicate/unknown fields, malformed UTF-8 and oversized body refused. Reuse actual sender, key and suppression stores; assert committed outbox idempotency, denial, scoped metadata and one durable row, revocation, and rate-limit response. No SMTP delivery, deployment or new schema. Explicit UTF-8 validation and guarded input-only JSON decoding exceptions return generic 400. CI must validate this acceptance before closure.
