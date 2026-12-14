# Immutable artifact storage

Issue #172, ADR 0143. Internal Business port IArtifactStore accepts an explicit tenant UUID and object UUID from trusted authorized application state. Artifacts are opaque **already encrypted** bytes, 1 to 8 MiB. No API route, attachment support, automatic mail upload, list/delete or presigned URL. PostgreSQL remains the source of truth; a future use case must persist the reference (key, length, SHA-256) independently and enforce tenant authorization.

A conditional immutable create returns Stored; existing identical bytes return an exact retry result. Existing mismatched content fails closed. Read validates length and SHA-256 against the independently held reference. Byte arrays returned by reads belong to the caller. Encryption, key management, transaction coordination, garbage collection and retention are deliberately outside this port. Failed/ambiguous writes may have committed; retry only with the same key and bytes.

Linux LocalArtifactStore uses an existing trusted 0700 root, tenant directories 0700 and object files 0600, create-new temporary, flush and no-overwrite move. Trusted ownership and ancestors are required; no hostile filesystem sandbox or power-loss claim. Crash-left temporary files require operator review. No production host registration or storage provisioning.

## Azure Blob (#173)

AzureBlobArtifactStore receives an explicitly configured private HTTPS BlobContainerClient. No implicit credentials, container creation, public access or service registration. Conditional upload with If-None-Match: *, single bounded upload, and streamed exact-length verified read. Only existing-object/precondition failures trigger exact retry comparison; other errors fail redacted. Caller configures identity, least privilege, private network, retry and timeout policy. Unit tests inspect SDK request options; actual Azure/Azurite acceptance and managed identity wiring remain separate.

## S3-compatible provider (#174)

S3ArtifactStore receives an explicitly configured IAmazonS3 with HTTPS and a private bucket. Uses conditional PutObject (If-None-Match: *) and bounded streamed reads; 412 alone invokes exact retry, 409 and other failures are redacted and require exact retry by caller. No ACL, bucket provisioning, default credential discovery or public URL in the adapter. Use a provider that demonstrably enforces atomic conditional create and supports the SDK's checksum behavior; validate compatible servers before deployment. SDK request/response tests do not establish SeaweedFS or other real-server compatibility.
