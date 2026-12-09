# ADR 0081 — Standalone DSN delivery-only host

Status: accepted (#109, parent #5; depends on #108).

Build a Linux console executable with no web server, source acquisition or report staging interface. Explicit positional configuration: collector ID, configured return path, absolute spool directory, absolute socket directory, absolute credential file, fixed delay seconds (1–30). No secret argument, environment fallback or configuration logging. Require separate existing private directories (0700), reject direct symlinks, and read exactly 32 raw bytes from the private credential file (0600); erase temporary bytes even on construction/read failure. Provision a high-entropy secret matching the receiver and stage owner, not a password. Operators must protect ownership, ancestors, file type and replacement; checks assume a trusted local filesystem, not an adversarial filesystem sandbox. Key rotation and source custody remain separate.

The host exclusively opens the existing pipeline and runs its fixed delivery pump; it creates no new attestation and accepts no source input. Only one owner can open the same spool; a future acquisition process must coordinate ownership rather than run a second pipeline on the same spool. SIGINT/SIGTERM request cancellation; await pump exit before disposal. Faults exit nonzero with static redacted diagnostic, no restart policy, public registration or production deployment. Existing frame expiry, retry and quarantine semantics remain unchanged.

Tests cover private configuration, exclusive ownership, cancellation/release and rejection of missing, oversized, nonprivate or symlinked credentials and invalid arguments. Console signal behavior and actual provisioned filesystem/UID/key custody still require deployment acceptance. No schema change.
