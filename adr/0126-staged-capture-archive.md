# ADR 0126 — Protected staged capture archive copy and verification

Status: accepted (#154, parent #5; depends on #152).

Copy only an explicit staged package under existing producer lock, strict inbox scan, separate private nonnested archive, canonical UUIDN.capture name. Validate bounded canonical header and exact wire digest; preserve exact bytes via private create-new temporary and no-overwrite rename. Exact retry compares bytes, selected temporary/conflict refuses. Independent verify reads only selected archive and checks same bounded parser; archive name is operator-selected, not cryptographic proof of capture ID. No source mutation, delivery acknowledgement inference, key/socket access, directory-wide archive quota or power-loss claim. Process acceptance exercises exact copy, retry, partial/corrupt target and independent verification. Archive custody must be independently established before release.
