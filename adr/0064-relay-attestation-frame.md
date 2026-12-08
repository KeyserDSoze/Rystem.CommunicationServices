# ADR 0064 — Authenticated collector attestation frame

Status: accepted (#98, parent #5).

Introduce a versioned binary frame and HMAC-SHA256 verifier with a separate deployment-only random 32-byte key and one configured collector ID. No production key/default, public route, host registration or production frame producer. A future isolated collector must independently verify relay-owned outcome evidence (not arbitrary inbound DSN, untrusted SMTP sender, ENVID or report fields) before signing; this HMAC authenticates the collector's assertion, not remote recipient nonexistence by itself. A compromised collector/key can attest false outcomes; scope, isolation, secret rotation and audit are operational prerequisites. Use a distinct key, not API key, DKIM KEK or SMTP credentials.

Frame v1, concatenated fields in this order; integers little-endian, ASCII fields no terminator except magic:
- 13-byte magic ASCII RYSTEM-DSN-1 followed by NUL (12 printable bytes + NUL).
- uint8 collector ID length 1–64; exact configured ID, ASCII letters/digits/dot/underscore/hyphen.
- int64 Unix issuance seconds; accepted from now-300 to now+30 inclusive.
- 32 ASCII lowercase UUID N feedback token (nonzero).
- uint8 count 1–20; each entry: uint16 address length 1–254, canonical ASCII recipient bytes, uint8 action (1 failed, 2 delayed, 3 delivered, 4 relayed, 5 expanded), uint8 enhanced status length 1–9, ASCII status. No duplicate recipients, compatible action/status class.
- uint32 raw MIME length 1–131072; exact raw bytes.
- final 32-byte HMAC-SHA256 over every preceding byte, including exact raw MIME (stronger than just its hash); no trailing fields.

Maximum packet 143360 bytes. Defensive snapshot, fixed-time MAC comparison before field parsing, bounded lengths and exact exhaustion, canonical token, freshness and exact identity. Verify before MIME parser/database lookup. AuthenticatedDsnIntake then invokes existing #97 exact ENVID and outcome matching, original recipient verification and monotonic bounce writes. Replay in freshness window remains possible, but writes are monotonic/idempotent; durable replay/acknowledgement and quarantine are not implemented. Missing/denied correlation cannot be treated as success. No secret/packet/recipient logging; key copied and cleared on dispose, temporary frame snapshot cleared. Wire result bounded, redacted, only internal.

Tests independently construct binary frames, verify positive, mutations, wrong key/identity, expiry/future, canonical fields and truncation, and exercise actual authenticated-to-correlated intake with stub stores and replay. No schema change (36). Actual trusted relay collector, independent evidence derivation, private acquisition channel, rotation and acknowledgement policy remain follow-ups. CI tracked in #98.
