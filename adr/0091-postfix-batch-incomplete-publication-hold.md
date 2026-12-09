# ADR 0091 — Bounded batch quarantine of incomplete publications

Status: accepted (#119, parent #5; depends on #118).

Keep single-file HoldIncomplete behavior. Add explicit HoldIncompleteBatch with 1–16 unique typed generation/kind/slot selections, never arbitrary paths. Acquire the existing exclusive owner lock; validate all committed bindings, outcome history, held records, selected private bounded temporary files and remaining hold capacity. Any unselected temporary, unknown entry or corrupt committed state fails closed. Before the first move require every selection to have exactly one temporary or held counterpart, not both or neither. Reject duplicate or invalid selections. Already-held selections are accepted on retry but not moved. Return count of newly held files.

Move each selected temporary to its canonical .held destination in deterministic ordinal order, using same-directory non-overwriting rename. Revalidate normal state after completion. Individual renames are independent, not a transaction: an I/O failure can leave partial progress, with retained bytes and no rollback or promotion. After investigating the fault, retry the same explicit batch. A held target remains reserved and does not satisfy history predecessor requirements. No automatic discovery, deletion, re-attestation, retention policy or production CLI. Existing trusted private directory, owner, file-type and ancestor assumptions remain; no hostile filesystem or power-loss durability claim.

Tests exercise lock exclusion, unselected/missing files, duplicate and excessive selections, permissions and destination collision preflight, successful batch, retry with already-held selections and preserved bytes/reserved targets. No runtime registration or schema change.
