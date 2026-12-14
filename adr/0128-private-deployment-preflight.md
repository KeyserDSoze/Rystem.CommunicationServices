# ADR 0128 — Private deployment preflight

Status: accepted (#156, parent #5).

Validate a narrow literal paths-file subset offline, private file/directory modes and owners, nonsymlink components, distinct nonnested mounts, bounded certificate/runtime/key files and port. No source execution, credential disclosure, Docker start or mutation. Explicit UID and trusted ancestors required. Structural checks are not certificate, role, runtime configuration or readiness verification. Synthetic tests in packaging CI.
