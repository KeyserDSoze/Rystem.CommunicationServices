# Immutable artifact storage

Issue #172, ADR 0143. Internal Business port IArtifactStore accepts an explicit tenant UUID and object UUID from trusted authorized application state. Artifacts are opaque **already encrypted** bytes, 1 to 8 MiB. No API route, attachment support, automatic mail upload, list/delete or presigned URL. PostgreSQL remains the source of truth; a future use case must persist the reference (key, length, SHA-256) independently and enforce tenant authorization.

A conditional immutable create returns Stored; existing identical bytes return an exact retry result. Existing mismatched content fails closed. Read validates length and SHA-256 against the independently held reference. Byte arrays returned by reads belong to the caller. Encryption, key management, transaction coordination, garbage collection and retention are deliberately outside this port. Failed/ambiguous writes may have committed; retry only with the same key and bytes.

Linux LocalArtifactStore uses an existing trusted 0700 root, tenant directories 0700 and object files 0600, create-new temporary, flush and no-overwrite move. Trusted ownership and ancestors are required; no hostile filesystem sandbox or power-loss claim. Crash-left temporary files require operator review. No production host registration or storage provisioning.
