# ADR 0108 — Compact applied receipts for retained DSN reservations

Status: accepted (#136, parent #5; depends on #135).

On Applied only, for retained ID r plus full uppercase SHA-256, publish a private 0600 checksummed receipt before deleting pending packet. Canonical filename <id>.applied, ASCII version, ID, uppercase SHA-256 of exact authenticated packet, uppercase SHA-256 of preceding lines, LF terminated, exactly 198 bytes. Create-new same-directory temporary, write-through and flush, no-overwrite rename. No sensitive report content in receipt. Checksum detects accidental corruption, not malicious owner tampering or independent acknowledgement proof. Existing exclusive private spool custody required.

Scan validates receipts, exact canonical bytes and identity uniqueness across all states. Independent bound 4096 receipts, outstanding capacity unchanged. Duplicate before capacity, including acknowledged retained reports; at full receipt capacity new retained stages return Full and retained attempts are not started (Idle if no eligible legacy packet). Legacy random-ID enqueue and applied removal unchanged. No expiry, eviction, replacement or semantic normalization. Receipt partial or overlap with packet fail closed without cleanup; operator recovery is a separate issue. Crash after acknowledgement but before receipt publication may replay; downstream idempotence is still required. No exactly-once or power-loss claim.

Tests exercise duplicate after acknowledged removal and restart/fresh timestamp, exact compact private receipt, full capacity and overflow, legacy delivery at full receipt capacity and actual collector process refusal for partial, overlapping or corrupt receipt. Synthetic files only; no operational data changes.
