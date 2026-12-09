# ADR 0092 — Offline ledger inventory

Status: accepted (#120, parent #5; depends on #119).

Provide explicit offline Inspect under the existing exclusive ledger ownership. The ordinary lock file may be created; no evidence file is modified, moved or removed. Reuse full committed binding, outcome, history and digest validation. Permit only canonical private bounded temporary and held files for this inspection; do not interpret uncertain contents. Refuse concurrent owners, unsafe permissions/symlinks, unknown names, malformed or orphan committed data and history gaps. Bound temporary and held counts independently to the existing maximum held count. Ordinary startup and batch recovery policies remain unchanged.

Return original and legacy binding counts, committed outcome count and logical byte sum (excluding the lock), plus a read-only ordered collection of typed generation/kind/slot selectors, held/temporary flag and logical size. Report both uncertain files for a conflicting target; do not resolve conflicts. No recipient, token, queue ID, raw envelope or digest in the inventory. Generation selectors are private administrative identifiers, not public metrics; redact string representations. No source chronology or file-time inference, no retention decision, automatic recovery, re-attestation, or deletion. Trusted owner, file-type and ancestor assumptions remain; no hostile filesystem or production throughput claim.

Tests exercise mixed legacy/current committed data, temporary/held conflict, redaction, lock exclusion, byte-for-byte unchanged evidence, normal startup refusal, unsafe files and corrupt committed state. No schema or runtime registration change.
