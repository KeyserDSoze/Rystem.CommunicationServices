# ADR 0124 — Private capture inbox diagnostics

Status: accepted (#152, parent #5; depends on #149).

Add offline inspect-inbox under same producer lock. Full bounded scan validates private paths, canonical IDs, uniqueness and size, accepts canonical temporary only in diagnostic mode. Every complete ready or staged package is parsed and its exact wire checksum verified; temporary bytes remain uncertain. Aggregate counts, remaining structural slots, complete and temporary logical bytes only. No package selector, secret, payload or digest output. No automatic replay, mutation or inferred acknowledgement/provenance; ordinary producer and consumer still reject temporaries. Process fixture covers exact counts, incomplete/corrupt states and 64 package bound including exact retry at capacity. No production data changed.
