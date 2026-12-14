# ADR 0194 — Private ingress route contract

Issue #223, parents #7/#6. Add the missing POST domain release route to the private ingress; exact case-sensitive audit route. Existing backend authorization and CSRF remain authoritative. Add static literal endpoint-to-map coverage and synthetic ingress forwarding/denial fixtures. Static coverage is one-way and does not prove that every possible regex expansion is a backend route, or that authorization works; review changes and execute integration tests later. No public email edge changes. Tests not run manually.
