# ADR 0033 — API key credential and grant contract

Status: accepted for domain primitives (#67, parent #28).

Bearer syntax is exactly rystem_v1_<32 lowercase hex UUID without hyphens>.<64 lowercase hex characters>. The UUID is a public lookup selector, not authentication. Secret uses 32 bytes from the cryptographic RNG. The stored digest will be SHA-256 of the entire canonical ASCII token (including format version and public ID), not a password hash; the secret has 256 bits of random entropy. Verification requires matching public ID and a 32-byte digest, uses FixedTimeEquals for digest comparison, rejects malformed or oversized inputs and does not normalize credentials. Network-level uniform failure responses, rate limits and lookup controls remain future work.

Generated material exposes only the public ID through default JSON serialization, redacts ToString and permits one explicit RevealOnce call per in-memory instance, including concurrent callers. CopyDigest returns a defensive copy. Temporary byte buffers are cleared; immutable managed strings cannot be guaranteed erased. One-time disclosure across HTTP requires transactional issuance and no-store handling; this class alone does not establish that guarantee. Never persist or log the bearer value. No production secret or key is generated during startup.

Issuance accepts 1–100 unique explicit email.send grants to immutable sender or group UUIDs; no wildcard, unknown actions, target kinds or empty IDs. Shape validation is separate from target ownership and eligibility, which must be checked in a locked transaction. Group authorization now requires explicit current enabled state; missing state defaults to false. An independent direct grant can still authorize its target. Existing group membership remains administrative intent only.

Next steps: immutable key metadata and digest/grants persistence, expiry/rotation/revocation/audit with RLS and least privileges; separate lookup/authentication capability and rate limits; current sender/domain policy and group version checks before dispatch (#62). No migration, runtime registration or public issuance/authentication/send endpoint here.
