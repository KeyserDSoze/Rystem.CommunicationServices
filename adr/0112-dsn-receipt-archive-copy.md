# ADR 0112 — Deterministic protected applied receipt archive copy

Status: accepted (#140, parent #5; depends on #139).

Use explicit offline one-receipt selection, UTC closure and operator confirmation of closure/no holds. Same 30-day inclusive policy, complete structural scan under exclusive spool lock; unknown receipt, any outstanding packet or receipt temporary, or recent closure rejects. Existing private 0700 archive directory separate and lexically nonnested from source; trusted ancestors and custody required. No key, socket, delivery or report access.

Archive name <retained-id>.archive; exact 246 bytes: ASCII RDSNARC1 (8), signed Int64 little-endian UTC ticks (8), exact validated canonical v1 receipt (198), raw SHA-256 of preceding bytes (32). Receipt has its own existing checksum. Private 0600 create-new .archive.tmp, write-through/flush, no-overwrite same-directory rename. Refuse any selected temporary, unsafe target or mismatched content; exact retry returns alreadyArchived without modifying either file. A checksum is not authentication against a trusted owner. No directory-wide archive quota or shared archive lock; same-target concurrent publication cannot overwrite. Source reservation remains in place. No deletion, retirement, expiry, capacity release, independent archive verification or power-loss guarantee. Later independent verification and retirement must preserve deduplication.

Process tests validate exact independent binary encoding, mode, idempotence, closure and confirmation checks, uncertainty, source custody, symlinks, conflicting or partial archives, unchanged source and capacity, exclusive owner. Only disposable test data.
