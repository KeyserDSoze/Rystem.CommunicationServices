# ADR 0120 — Public HTTPS to real Postfix acceptance

Status: accepted (#148, parent #5; depends on #145/#146).

Extend the existing isolated hosted Postfix acceptance (same CI filter). Add separately granted ingress, key authentication and status roles to existing send authorization, enqueue, worker and signing roles. Issue real test credential and use actual HTTPS API for the positive submission; check committed ID, pending metadata and no duplicate. Existing stale/suppression cases remain direct fenced fixtures to exercise authorization at handoff. Run existing hosted DKIM/SMTP worker against isolated Postfix, then restart and verify public accepted_by_transport status, exact same-ID idempotent replay, no extra attempt, existing direct replay and independently verified captured-wire DKIM. No production network, no new schema or transport behavior; SMTP acceptance is not final delivery.
