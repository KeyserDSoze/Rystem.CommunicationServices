# ADR 0143 — Bounded immutable artifact storage

Status: accepted (#172, parent #10).

Explicit tenant/object UUID, bounded already encrypted opaque bytes, conditional create and exact retry, independent length and SHA-256 reference. Local private Linux adapter first, no public API, deletion, automatic message storage or encryption claim. Trusted custody and future authorized use-case integration required. Unit tests cover retry, tenant namespace, integrity and modes.
