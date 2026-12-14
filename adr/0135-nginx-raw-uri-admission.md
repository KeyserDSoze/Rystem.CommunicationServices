# ADR 0135 — Raw URI and bounded edge admission

Status: accepted (#163, parent #5).

Reject requests whose raw URI differs from normalized path; the public API has no query contract. Prevent cross-parser ambiguity rather than proxying raw aliases. Always no-store, global per-server-name request and connection limits in addition to peer limits, bounded bursts, read timeout aligned with cooperative backend deadline. No retries or new public routes. Synthetic burst and path controls. Limits remain per instance, not distributed.
