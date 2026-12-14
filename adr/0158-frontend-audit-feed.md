# ADR 0158 — Administrative audit feed

Issue #187, parent #6. Both ready session types can read only the current tenant's recent audit feed. Limit 50 or 100; validate tenant identity and bounded event shape, while allowing actor tenant to differ for platform-originated events. Explicit refresh and expandable event identifiers, no export, persistent storage, mutation or cross-tenant selector. Known actions translated; unfamiliar well-formed action codes shown literally. Synthetic browser coverage, not actual backend acceptance.
