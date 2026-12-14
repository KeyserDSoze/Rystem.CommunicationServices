# ADR 0244 — Distinct key-ring acceptance metadata and probe

Issue #273. Accept the explicit KeyRingCheck candidate mode in offline metadata review and platform HTTPS acceptance. Require exact boolean readiness shape, startup ring success separately from database readiness, and unchanged route denial. Reject incorrect mode or numeric JSON boolean aliases. GET-only; a startup report does not prove ongoing availability, storage persistence, key custody or private routing. Synthetic tests prepared, no live request, test or tag.
