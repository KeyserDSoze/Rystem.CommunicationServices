# ADR 0139 — Protected backup artifact manifest

Status: accepted (#168, parent #10; relates #5).

Six explicit already encrypted artifacts, operator-confirmed custody, private modes/owner, bounded streamed SHA-256, canonical deterministic manifest, atomic no-overwrite publication, exact retry and independent verification. Reject missing/extra/partial/unsafe files and changed content. No backup creation, encryption detection, signature, restore, deletion or power-loss guarantee. Consistent capture and independent authenticated encryption/custody required. Synthetic tests and isolation-first recovery runbook.
