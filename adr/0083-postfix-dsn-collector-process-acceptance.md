# ADR 0083 — Actual Postfix permanent DSN through standalone collector

Status: accepted (#111, parent #5).

CI 48276824309 and 48277256654 validated host and process lifecycle (#109/#110). Extend the existing isolated permanent DSN lab, keeping its independent local outcome and original generation checks. Stage actual captured wire with the already verified fixed synthetic outcome through the pipeline, reject mismatched token, dispose the producer owner, then launch the actual built Linux apphost with private synthetic credential. Bind the real authenticated local socket and existing correlated application with stub persistence.

Hold the scoped hard-bounce write before acknowledgement to verify the exact attempted packet remains on disk; then release the receiver and require applied-only removal, one scoped write, one correlation lookup and retained unrelated partial publication quarantine. No new attestation by the host. Bounded timeout and process cleanup; graceful signal behavior remains separately covered by #110. The existing actual Postfix MIME/attestation test still runs via the same filter. No real PostgreSQL in this new path, no production provenance or automated capture, no live deployment. No schema change.
