# ADR 0096 — Independent read-only archive verification

Status: accepted (#124, parent #5; depends on #123).

Verify one explicitly identified canonical RCSARCH1 file in an existing private archive directory without opening the source ledger or extracting records. Reject unsafe permissions/symlink, incomplete counterpart, oversized file, wrong outer SHA-256, magic, generation, invalid closure tick range, record count, length, order, duplicate, gap or trailing bytes. Require exactly one original v2 binding first, followed by bounce slots then defer slots, each contiguous from zero. Reuse shared original/outcome record parsers for canonical header, exact identity/token/digest and strict envelope/outcome grammar. Check duplicate outcome payload digests per kind. Read bounded records and clear temporary payload buffers. The archive is immutable by contract under trusted operator custody; not a hostile filesystem sandbox.

CLI archive-verify emits only original/outcome counts and committed logical bytes or fixed redacted failure. No source path, extraction, writes, restore, retirement, deletion or automatic re-attestation. The checksum is not a MAC; verification cannot establish source provenance, completeness relative to a removed source, or truth of closure assertions. Independent backup and retention authorization remain separate.

Tests verify with source fixture removed, valid multi-record archive, exact bytes and refusal of altered digest, rehashed invalid count/embedded envelope, incorrect return path, permissions and incomplete counterpart. Actual process acceptance tests source-independent verification and rehashed corruption. No schema/runtime registration change.
