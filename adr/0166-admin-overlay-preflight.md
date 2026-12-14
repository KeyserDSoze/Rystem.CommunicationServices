# ADR 0166 — Offline administrative overlay preflight

Issue #195, parent #7. Separate strict paths input, reviewed digest-pinned ingress image, disjoint mounts and ports, dedicated TLS file set owned by UID 101, operator-owned static tree with bounded allowed assets and no links. No secret output, no Docker or network calls. Structural only: does not prove ancestor custody, certificate validity, artifact integrity, or actual Compose configuration; run the existing base preflight separately. Fixtures prepared; validation pending.
