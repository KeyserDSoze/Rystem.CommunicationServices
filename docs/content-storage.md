# Content storage

Stored mail and [attachments](public-email-api.md#attachments) are kept outside the database. The process encrypts the bytes before they are written (AES-256-GCM, a data key for every object, wrapped by the operator's key and kept in PostgreSQL) and verifies length and digest when it reads them back. Object names hold two identifiers and nothing else: `content/v1/{organization}/{content}`.

Every process that writes or reads content needs the same settings; the attachment cleanup needs the store but no key.

| `ContentStorage:Mode` | Where | Settings |
| --- | --- | --- |
| *(empty)* | storage is off | |
| `Local` | a private folder on one server | `ContentStorage:Local:Path`, and `ContentStorage:Local:AllowInProduction=true` outside development |
| `AzureManagedIdentity` | a private Azure Blob container | `ContentStorage:Azure:ContainerUri`, `ContentStorage:Azure:ManagedIdentityClientId` |
| `S3Compatible` | a private bucket | `ContentStorage:S3:Endpoint`, `Region`, `Bucket`, `AccessKey`, `SecretKey` |

The encryption settings, key rotation and what a lost key means are in [mailboxes](mailboxes.md#content-storage).

## S3-compatible servers

- The endpoint is HTTPS with a DNS name and a certificate the process trusts; no IP address, no loopback, no path. Path-style addressing is used. Only the configured credentials are used, never the ambient chain.
- The server must honour `If-None-Match: *` on `PutObject` and on `CompleteMultipartUpload`: it is what keeps an object from being replaced. A server that ignores the header silently would allow it, so check with the lab or your server's documentation.
- Files above 8 MiB go up in parts of 8 MiB. Add a lifecycle rule that aborts incomplete multipart uploads after a day: a process that is killed leaves its parts behind.
- The credentials need `GetObject`, `PutObject`, `DeleteObject` and `AbortMultipartUpload` on the bucket, and nothing else.
- Turn off public access. With versioning on, deleted content stays in old versions until a lifecycle rule removes them.

## Azure Blob Storage

The identity needs *Storage Blob Data Contributor* on the container only. The [Azure installation](azure-install.md) creates the container, the identity and the key. Soft delete keeps removed blobs recoverable for the configured days.

## Checking a store

`bash tools/content/run-object-store-lab.sh` runs the store against SeaweedFS (S3) and Azurite (Blob) in containers, over TLS: round trips up to 50 MiB, reading from an offset, refusal to replace an object, deletion and no leftovers of a refused upload. It passed on the revision recorded in [the evidence](../specs/evidenze.md). Neither is Amazon S3 or Azure; no real service or on-premises server has been tried (task T110).

## Backup

See [backup and recovery](backup-recovery.md#stored-content-mail-and-attachments).
