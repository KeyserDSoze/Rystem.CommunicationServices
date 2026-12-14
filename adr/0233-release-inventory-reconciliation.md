# ADR 0233 — Offline release inventory reconciliation

Issue #262. Reconcile strict version-1 split TLS release metadata with both reviewed Terraform inventory values. Require exact selected profiles, deterministic names, fixed repository, digest, private visibility and ports, exact pinned slots/names/versions and intended reader names; refuse unbound grants. Existing private JSON custody and release validation reused. This is metadata agreement only: neither actual state nor configuration hashes or permission evidence is verified. No state import, deployment, tests or tag.
