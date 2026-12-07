# ADR 0039 — Administrative API key HTTP boundary

Status: accepted (#73, parent #28).

Expose tenant-scoped issue/list/rotate/revoke under /api/admin/email/api-keys. Reuse ready-admin policy, claim-derived actor, CSRF on mutations and existing HTTPS/loopback/no-store middleware. Explicit request DTOs with nullable required fields, exact action and string target kind; reject unknown body fields, empty IDs, duplicates and out-of-bounds lifetime/grants. Do not bind tenant or grant changes in rotation. Store rechecks actor and eligibility transactionally.

Only successful committed issue/rotate returns explicit key metadata plus complete secret, through RevealOnce; response DTO redacts ToString. List returns metadata only, never digest, secret or material object. No exactly-once network guarantee: lost responses require explicit reissue/revoke; repeated rotation of old ID conflicts. No body logging or caching. Revoke is idempotent, metadata shows historical replacement linkage. No public API-key authentication/send registration. Schema 25 unchanged. Tests exercise real PostgreSQL HTTP including production restricted roles, first password change, CSRF, tenant isolation, strict request validation, disclosure, rotation and revocation. CI tracked in #73.
