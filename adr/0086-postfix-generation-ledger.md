# ADR 0086 — Bounded original-generation consistency ledger

Status: accepted (#114, parent #5; depends on #113/#103).

Persist an independently verified original submission binding: instance, queue ID, capture-owned generation, expected ENVID and SHA-256 of the exact validated original envelope snapshot. Reuse the strict envelope parser; never derive trust from the report. The snapshot itself remains the caller's custody responsibility. Equality is consistency only, not provenance or tamper resistance against the service owner.

Separate existing private Linux directory (0700), private files (0600), exclusive owner lock; canonical versioned bounded ASCII records; flush then same-directory rename without replacement. Maximum 256 entries. Exact duplicate is idempotent, conflicting generation, token or instance/queue pair denied, including reused queue ID until explicit retention policy exists. No automatic eviction, no re-attestation, no source deletion. Malformed, duplicate or interrupted publication fails closed and remains for operator review; no automatic recovery or power-loss durability claim. Operator must protect directory ownership, file types and ancestors; not a hostile filesystem sandbox.

Tests cover exact snapshot binding across restart, collisions, capacity, exclusive owner and retained fault state. Native isolated Postfix lab registers original snapshot before permanent outcome and verifies after reopening; no production capture or source-specific trust policy. No runtime registration or schema change.
