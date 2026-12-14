# ADR 0130 — Explicit trusted public proxy

Status: accepted (#158, parent #5).

Opt-in exact immediate peer IP; only actual HTTPS and one canonical X-Forwarded-For can affect public API admission. Fail closed on missing/malformed trusted header, ignore direct spoofing, preserve transport and admin behavior. Validate configuration at startup. Network isolation required; no automatic enablement. Tests cover spoofing and malformed inputs.
