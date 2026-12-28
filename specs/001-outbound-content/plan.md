# Implementation Plan: Outbound email content, addressing and attachments

**Branch**: `main` | **Feature Directory**: `specs/001-outbound-content` | **Date**: 2026-12-23, updated 2026-12-24 | **Spec**: [spec.md](./spec.md)

## Summary

**MVP**: keep the implemented HTML slice (transport validation fixed in `c3c3442`), add Cc/Bcc/Reply-To, sender display names and an OpenAPI description, then prove legitimacy through real delivery. Templates (feature 011) and relay plus direct-MX delivery (feature 002) are also MVP and build on this send contract.

**Later**: an encrypted streaming content store, a ClamAV scanner port, tenant attachment policy, a staged upload API, streaming composition/signing/transport for large messages and finally attachment references in the send request.

Every phase commits green. Attachment capabilities stay disabled by default, and the send API accepts attachment references only after the worker can dispatch them. The MVP needs no new external service.

## Technical Context

**Language/Version**: .NET 11; SDK selected by `global.json`; TypeScript portal
**Primary Dependencies**: ASP.NET Core, MimeKit/MailKit 4.18.2, Npgsql, `AWSSDK.S3`, `Azure.Storage.Blobs`, .NET `AesGcm`; ClamAV `clamd` as an external process. No new NuGet package is required.
**Storage**: PostgreSQL for metadata, state and references; S3-compatible or Azure Blob object storage for attachment bytes; private local filesystem for development
**Testing**: xUnit domain/application/infrastructure tests with real PostgreSQL (`TEST_POSTGRES`); Playwright; environment-gated clamd, object store and TLS relay labs
**Target Platform**: Linux containers; Docker/on-premises and Azure baseline
**Project Type**: Modular-monolith backend with REST API, hosted workers and web portal
**Performance/Scale**: 52,428,800 attachment bytes and 72 MiB MIME per message; under 64 MiB extra live managed memory per dispatched message (proposed); one dispatch at a time per process as today
**Constraints**: Tenant-scoped durable content; no payload logging; exact idempotency; `required` scanning never bypassed; no retry after durable handoff

## Constitution Check

- [x] Domain boundaries are preserved: pure rules in `Domains/Mail` and `Domains/Email`, ports in `Business/Mail`, adapters in `Infrastructures`.
- [x] TDD and integration coverage are planned per phase.
- [x] Tenant isolation and denied-access behavior are required (RLS, restricted functions, one indistinct error for foreign references).
- [x] Payload privacy, scan gate, encryption and retention are explicit.
- [x] Durable acceptance and uncertain transport outcomes remain distinct.
- [x] ADR, docs and migration behavior are part of the change.

## Design and Research

### Existing architecture

The public endpoint parses bounded JSON and calls Business authorization/outbox services. `EmailSubmission` is immutable. PostgreSQL schema 38 holds `email_outbox`; restricted `SECURITY DEFINER` functions implement enqueue, claim, begin, complete and retention, each granted to a dedicated role whose exact function set is verified at startup. The worker composes with `MimeKitEmailComposer`, signs with `CurrentDkimSigner`/`DkimMimeSigner`, records the durable handoff and sends with `MailKitEmailTransport`. See [spec](spec.md#existing-behavior-and-gap) for limits and the HTML dispatch correction.

### Decisions applied

| Decision | Source |
| --- | --- |
| Object storage for bytes, encrypted before upload, PostgreSQL metadata, no durable local queue | ADR 0252 |
| ClamAV behind a port; `off`/`required`; unavailable refuses as retryable | ADR 0252 |
| 50 MB and 20 attachments ceiling; tenants lower | ADR 0252 |
| Staged upload then references | Product owner |
| HTML bounds and v1/v2 fingerprints | ADR 0251 |

Two ADRs (next free numbers): an MVP one for address roles, fingerprint v3, display names and the OpenAPI description (phase 4), and an attachment one for the upload contract, encryption format, lifecycle and large-message timing (phase 9).

### Sender display name (MVP)

- Domain rule in `src/backend/Domains/Email/SenderDisplayName.cs`.
- `email_senders` gains `display_name` and `profile_version`. The send fence keeps using `version`, which renaming must not touch.
- The enqueue function copies the current name into `email_outbox.from_display_name`, so no new argument or fence change is needed; the claim function returns it; payload purge clears it.
- The composer passes it to `MailboxAddress`; MimeKit encodes non-ASCII names (RFC 2047), keeping the seven-bit wire. Tests must cover long and non-ASCII names through the transport's re-serialization equality check.
- Extend the audit action constraint with `sender.display_name_changed` and the tenant role column grants and their guard in `TenantDatabase.cs`.

### OpenAPI description (MVP)

A hand-written `src/backend/Applications/Email/openapi/email-v1.json`, embedded in `Applications.csproj` and mapped next to the public routes. The endpoints parse raw requests, so generated metadata would describe them poorly; no new runtime package. JSON lets tests read it with `System.Text.Json`. NGINX gets an exact `GET` location. An independent validator runs from `tools/openapi/`.

### Internal contracts (Later)

Names are shared with features 004, 008 and 009 and must not be duplicated.

```csharp
namespace Rystem.CommunicationServices.Business.Mail;

public readonly record struct ContentKey(Guid TenantId, Guid ContentId);

// Envelope is opaque protection metadata (format version, KEK id, wrapped data key), at most 256 bytes.
public sealed record ContentReference(ContentKey Key, long Length, string Sha256, byte[] Envelope);

public interface IContentStore
{
    Task<ContentReference> PutAsync(ContentKey key, Stream content, long maximumLength, CancellationToken ct);
    Task<Stream> OpenReadAsync(ContentReference reference, long offset, CancellationToken ct);
    Task DeleteAsync(ContentKey key, CancellationToken ct);
}

public enum ContentScanOutcome { Unavailable = 0, Clean = 1, Infected = 2 }
public sealed record ContentScanResult(ContentScanOutcome Outcome);

public interface IContentScanner
{
    Task<ContentScanResult> ScanAsync(Stream content, long length, CancellationToken ct);
}
```

- `PutAsync` is create-only, never needs the length in advance, fails above `maximumLength` leaving nothing readable, and returns plaintext length and SHA-256. A retry uses a new `ContentId`.
- `OpenReadAsync` returns a readable stream of plaintext from `offset`; authentication failure, truncation or (for a full read) length/digest mismatch throws. `DeleteAsync` is idempotent.
- Errors are redacted: `ContentUnavailableException` (retryable) and `ContentIntegrityException` (permanent).
- Callers authorize access and persist the reference in their own rows. **Row before object, object before row deletion**: every object has a database row, so orphan collection never lists a bucket.
- `ContentScanResult` carries no signature name outside the adapter.

### Content encryption (Later)

Per object: random 256-bit data key, AES-256-GCM over 64 KiB plaintext chunks, nonce = random 4-byte prefix + 8-byte chunk counter, associated data = format version, tenant ID, content ID, chunk index and final-chunk flag. Truncation, reordering and cross-object substitution fail authentication. The data key is wrapped with an operator key-encryption key (KEK) and kept in the `Envelope` in PostgreSQL, so KEK rotation rewraps rows without rewriting objects and deleting the row destroys the live copy of the key. Configuration: `ContentStorage:Encryption:ActiveKeyId` and `ContentStorage:Encryption:Keys:<id>` (base64, 32 bytes) from secret configuration; retired keys stay readable. Follow the key custody rules of `DkimKeyProtector` (ADR 0022). A rewrap command is not part of this feature.

### Object backends (Later)

`EncryptedContentStore` implements `IContentStore` over an internal `IContentObjectBackend` (put ciphertext stream, open from offset, delete). Object name: `content/v1/{tenant:N}/{content:N}`.

- **S3-compatible**: multipart upload with 8 MiB parts, abort on failure, path-style and explicit credentials as in `S3ArtifactStorageConfiguration`; ranged GET. Buckets need a lifecycle rule aborting incomplete multipart uploads.
- **Azure Blob**: block blob streaming upload with `If-None-Match: *`, managed identity as in `ArtifactStorageConfiguration`.
- **Local**: private 0700/0600 layout like `LocalArtifactStore`; refused outside Development/Testing.

Configuration `ContentStorage:Mode` = `S3Compatible` | `AzureManagedIdentity` | `Local`; no default. HTTPS required for remote backends.

### Scanner (Later)

`ClamdContentScanner` uses `zINSTREAM` over TCP or a Unix socket (`ContentScanner:Clamd:Host`/`Port` or `SocketPath`), 64 KiB chunks, 60 s deadline, bounded response. `stream: OK` is `Clean`; `... FOUND` is `Infected` (including `Heuristics.Limits.Exceeded`); everything else, including size-limit errors, timeouts and connection failures, is `Unavailable`. Required clamd settings, documented and checked in the lab: `StreamMaxLength` and `MaxFileSize` at least 80M, `MaxScanSize` at least 200M, `AlertExceedsMax yes`. Without them clamd can report oversized content as clean. The 80M floor covers whole messages up to the 72 MiB ceiling that features 004 and 008 may scan through the same port; this feature scans outbound attachments.

### Upload flow (Later)

1. Authenticate, authorize sender, validate headers, read policy, reserve a `receiving` row with quota under the tenant lock.
2. Stream the request body to `IContentStore`, verifying declared length and SHA-256.
3. If `required`, scan by reading the stored object back.
4. Mark `ready` with verdict and envelope. On any failure the database is asked first whether the row is still a failed attempt; only then is the object deleted and the row released, so a completion whose answer was lost keeps its file (infected keeps a `rejected` row until expiry).
5. A `receiving` row older than 15 minutes is abandoned and reclaimable.

The route has its own request budget (8 concurrent, 4 for an organization and 2 for a key, 5 minutes, a lowest rate), sets `IHttpMaxRequestBodySizeFeature` per request and leaves the global 64 KiB limit unchanged. NGINX gets one upload location with `proxy_request_buffering off`, `client_max_body_size 51m` and longer timeouts, so payload is not spooled by the edge.

### Data model

Migrations take the next free number; no number is reserved. MVP migrations add only the address-role and display-name columns and function changes; the upload, attachment and policy objects below are Later.

- `email_uploads` (RLS, no runtime table grants): `tenant_id, id, key_id, sender_id, idempotency_key, content_id, file_name, media_type, length, content_sha256, descriptor_sha256, envelope, state, scan_verdict, scanned_at, created_at, expires_at, receive_until, content_deleted_at`; unique `(tenant_id,key_id,idempotency_key)`.
- `email_outbox_attachments`: `tenant_id, message_id, ordinal (1–20), upload_id`; cascade with the message, restrict on the upload.
- `email_outbox` additions: `to_count, cc_count, reply_to text[], attachment_count, content_bytes`. `recipients` keeps **all** envelope recipients in To, Cc, Bcc order, so existing suppression, bounce and feedback functions apply unchanged to every address. Null counts on old rows mean all To.
- `email_attachment_policies` and `email_attachment_policy_audit` (RLS).
- Functions: upload reserve/complete/fail/read/delete and `upload_resolve` (returns descriptor digest and length even after expiry, for replay); extended enqueue; worker attachment read and scan-verdict record; begin extended to refuse unscanned attachments under `required`; content retention claim/confirm; retention extended to scrub `reply_to`.
- Roles: new `ConnectionStrings:PostgresEmailUpload` and `PostgresContentRetention`; worker and enqueue grants change and must be reapplied offline, as in ADR 0251.
- Startup guards must be updated with every change: `RuntimeDatabaseGuard` (table count), `TenantDatabase` (RLS and private table lists), each store's exact function set, and `PostgresAdministratorStore.SchemaVersion`.

### Fingerprint v3

Used when Cc, Bcc, Reply-To or attachments are present and there is no `unsubscribe` option; the [version sequence](spec.md#idempotency-fingerprint-versions) is defined in the spec. `lp` is a big-endian uint32 length plus strict UTF-8.

```text
lp("rystem.email.submission.v3") lp(senderId:N) lp(from)
count(to) lp(to)*  count(cc) lp(cc)*  count(bcc) lp(bcc)*  count(replyTo) lp(replyTo)*
lp(subject) flag(text) lp(text|"") flag(html) lp(html|"")
count(attachments) descriptorDigest*        (32 bytes each)

descriptorDigest = SHA-256( lp("rystem.email.attachment.v1") lp(fileName) lp(mediaType)
                            uint64be(length) contentSha256[32] )
```

`count` is a big-endian uint32 and `flag` is one byte, `0` for an absent body and `1` for a present one.

Upload IDs are not fingerprinted: re-uploading identical files and replaying the same key returns the original message. The descriptor digest stays on the upload row after file names are scrubbed, so replay works for the whole idempotency horizon. The database compares version and fingerprint for every replay and, while payload exists, the stored fields and attachment digests.

### Enqueue checks (Later)

Replay is decided first and ignores upload expiry and policy. A new message requires, under the tenant row lock: attachments enabled; every upload owned by tenant, key and sender, `ready` and unexpired; verdict `clean` if policy is `required`; current count, per-file and total limits; retained-bytes quota; then the existing suppression, capacity and rate checks. Content retention takes the same tenant lock first.

### Composition, signing and transport (Later)

MVP changes to these components are limited to the accepted MIME shapes, Cc, Reply-To and the display name.

- `OutboundEnvelope` carries To, Cc, Reply-To and the full envelope recipient list.
- `OutboundEmail` replaces the `byte[]` with a re-openable, length-known MIME source; maximum 75,497,472 bytes. The same constant bounds the DKIM signer.
- The composer builds `multipart/mixed` (body part or `multipart/alternative`, then attachments in order) with `MimeContent` over content streams, RFC 2231 file names and base64.
- The worker writes unsigned then signed MIME into an ephemeral spool (`EmailOutbox:SpoolDirectory`, private, encrypted with a per-process random key in the same chunked format, seekable), parses with `MimeMessage.Load(stream, persistent: true)`, and deletes files in `finally` and at startup. An attempt reserves its room in the spool before it reads anything (at most 144 MiB, within `EmailOutbox:SpoolSizeMiB`), so concurrency never overflows it. This is scratch space, not a queue.
- The transport validates the exact allowed MIME tree and header set (single text, alternative, or mixed; no `Bcc`), compares a streaming hash of the re-serialized message, checks the advertised `SIZE` and returns a new definitive outcome `RejectedTooLarge` before `MAIL FROM`. Feature 002 adds `IDeliveryTransport` for direct delivery; it must report the same definitive too-large refusal as `message_too_large`.

### Timing (Later)

With `b = content_bytes`: claim lease `120 s + b/262144 s`; preparation budget `30 s + b/1 MiB s`; handoff lease `120 s + b/131072 s`; dispatch handoff budget and transport timeout `60 s + mimeLength/262144 s`, capped at 600 s and always shorter than the handoff lease. Values are computed in SQL for leases and in Business for budgets and covered by tests at 0 and the maximum. Shutdown during a long transfer yields `uncertain`, as today. A process makes several attempts at once, with a share for each organization, and only a claim that asks for messages with files is given them (ADR 0282).

### Worker failure mapping (Later)

| Condition before handoff | Result |
| --- | --- |
| Content store or spool unavailable, scanner `Unavailable` | Retry (existing 5 attempts) |
| Content missing, tampered or unknown KEK ID | Retry for unknown KEK; `permanent_failure` for missing or tampered |
| `Infected` at dispatch, now or recorded before | `attachment_rejected`; an infected verdict is never overwritten |
| Relay `SIZE` too small | `message_too_large` |

A scan at dispatch happens only when policy became `required` after acceptance of unscanned content.

### Expected project paths

```text
src/backend/Domains/Email/{EmailSubmission,SenderDisplayName}.cs
src/backend/Business/Email/ISenderStore.cs
src/backend/Infrastructures/Email/PostgresSenderStore.cs
src/backend/Applications/Email/{SenderEndpoints,openapi/email-v1.json}
src/frontend/SenderPanel.tsx
src/backend/Domains/Mail/{AttachmentDescriptor,AttachmentPolicy}.cs
src/backend/Business/Mail/{IContentStore,IContentScanner}.cs
src/backend/Business/Email/{EmailTransport,EmailOutboxService,OutboxDispatchService,UploadService,IUploadStore,AttachmentPolicyService,IAttachmentPolicyStore,ContentRetentionService}.cs
src/backend/Infrastructures/Storage/{EncryptedContentStore,ContentEncryption,IContentObjectBackend,LocalContentBackend,S3ContentBackend,AzureBlobContentBackend}.cs
src/backend/Infrastructures/Scanning/ClamdContentScanner.cs
src/backend/Infrastructures/Email/{MimeKitEmailComposer,DkimMimeSigner,CurrentDkimSigner,MailKitEmailTransport,OutboundSpool,PostgresUploadStore,PostgresAttachmentPolicyStore,PostgresContentRetentionStore,PostgresEmailOutboxStore,PostgresOutboxWorkerStore}.cs
src/backend/Infrastructures/Administration/AdministrationMigration<next>.cs
src/backend/Applications/Email/{PublicEmailEndpoints,UploadEndpoints,AttachmentPolicyEndpoints,EmailAttachmentsConfiguration,ContentRetentionHostedService}.cs
src/backend/Applications/Storage/ContentStorageConfiguration.cs
src/frontend/{AttachmentPolicyPanel.tsx,api.ts,App.tsx,PortalNavigation.tsx,i18n.ts}
tests/backend/Domains.Tests/ · tests/backend/Applications.Tests/ · src/frontend/tests/
deploy/ · tools/content/
```

**Structure Decision**: Extend existing projects; no new backend project. `IArtifactStore` is unchanged.

## Phases

Numbers match [tasks.md](tasks.md). Phases 1 and 2 are done history.

**MVP**

3. Fix HTML transport validation (done in `c3c3442`; CI and Postfix lab evidence pending).
4. Cc, Bcc, Reply-To, fingerprint v3 and the MVP ADR.
5. Sender display name: persistence, admin API, portal, composition.
6. OpenAPI description and contract tests.
7. MVP acceptance, including the real relay, then MVP release gate.

**Later**

8. Content store port, encryption and three backends.
9. Attachment ADR and scanner port with clamd adapter.
10. Tenant attachment policy, admin API and portal.
11. Staged upload API and unreferenced content cleanup.
12. Large-message composition, signing, spool, transport and leases (no public attachment acceptance yet).
13. Attachment references in send, worker hydration and referenced-content retention.
14. Edge, containers, docs and local acceptance; external acceptance and release gate.

The OpenAPI description is extended by phases 11 and 13 as their routes and fields appear.

## Risks and Rollback

- Features 002 (delivery units) and 011 (templated enqueue) change the same stored functions. Each migration starts from the latest definition and keeps the others' behavior; feature 001 phases 4–6 go first, as 011 assumes.
- MVP: the display-name and address-role migrations change enqueue and claim functions; upgrade offline, regrant, and restart application and worker together.
- MVP: deliverability depends on the relay, DNS records and domain reputation; this feature cannot guarantee inbox placement, only record it.
- Stored-function signature changes affect restricted roles; each phase with a migration needs an offline upgrade, regrant and app/worker restart together. Mixed old/new processes are not supported.
- Old workers cannot dispatch messages with Cc/Bcc roles or attachments; drain or stop workers before enabling.
- A changed fingerprint can affect old-message replay; v1/v2 stay byte-identical and are covered by pinned vectors.
- Size limits can disagree across NGINX, Kestrel, policy, scanner, signer and relay; boundary tests cover each.
- Spool space: at least 200 MiB private scratch per dispatching process; the current Compose `tmpfs` of 32 MiB is too small.
- Lost KEK means lost content. Back up keys separately from the database and objects.
- Database backups retain wrapped data keys until they expire, so deletion is complete only after backup expiry.
- Restore order: database, then objects; missing objects fail messages safely.
- Roll back by disabling `EmailAttachments:Enabled` (uploads and references are refused; accepted messages still dispatch). Do not delete data or roll back migrations destructively.

## Complexity Tracking

| Exception | Reason | Simpler alternative rejected because |
|---|---|---|
| Durable attachment storage boundary | Accepted messages must be restart-safe and retainable. | In-memory bytes or storing only final MIME would lose reliability or break pre-dispatch fencing. |
| Encrypted ephemeral spool | DKIM body hash, size check and send each read a 70 MB message. | Buffering in memory violates 001-FR-014; re-composing from object storage three times risks signing bytes that differ from those sent. |
| Own chunked AEAD format | Streaming, ranged, authenticated reads on any backend. | Provider-side encryption does not encrypt before upload; one-shot AES-GCM needs the whole object in memory. |
