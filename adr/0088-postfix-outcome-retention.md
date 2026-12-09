# ADR 0088 — Original-generation-bound outcome retention

Status: accepted (#116, parent #5; depends on #115).

Retain independently verified structured defer and bounce snapshots alongside the original generation ledger. Require exact identity and token, retained v2 envelope and the strict existing outcome parser; digest-only legacy bindings cannot authorize storage. One immutable file per generation/kind, canonical versioned header binds generation, token, original envelope digest, outcome kind and SHA-256 of exact outcome. Limit payload to 64 KiB, header to 256 bytes and total outcome count to twice the generation limit. Publish by flush and same-directory rename without replacement. Exact duplicate is idempotent; changed snapshot conflicts, even if valid. This intentionally cannot track multiple successive same-kind outcomes yet.

On every ledger scan verify all outcome files against their original retained envelope and parser. Orphan, malformed, mismatching and interrupted publication fail closed without deletion. Explicit retrieval returns defensive caller-owned bytes; erase temporary copies. No source provenance inference, automatic re-attestation, retention or recovery. Trusted owner/ancestors and sensitive metadata custody remain requirements; digest is not a MAC or protection against owner tampering. No power-loss durability claim.

Tests cover generation/recipient/action mismatch, immutable duplicates/conflict, restart, defensive retrieval, tamper, orphan and partial state. Native isolated lab retains the real defer snapshot before advancing to permanent failure; real permanent structured bounce capture is still pending. No schema or runtime registration change.
