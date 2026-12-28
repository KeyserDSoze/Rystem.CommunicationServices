# ADR 0282 — Attachments on the send API

Status: accepted. Feature [001](../specs/001-outbound-content/spec.md), US-001-02 and US-001-04, [plan](../specs/001-outbound-content/plan.md), issue #282. Guides: [public email API](../docs/public-email-api.md#attachments), [attachment policy](../docs/attachment-policy-administration.md), [database](../docs/database-runtime.md), [Azure installation](../docs/azure-install.md).

## Context

The send API carried text and HTML. Files of up to 50 MiB change its size class: they cannot travel in a JSON request, be held in memory or be handed on unchecked, and they stay with the platform until the message's content is erased.

## Decision

**Upload first, then refer.** One authenticated request per file (`POST /api/email/uploads`, the body is the file) returns an upload; `attachments` of a send request names uploads of the same organization, API key and sender. At most 20 files and 52,428,800 bytes in one message. Upload IDs are not part of the fingerprint: [v3](../specs/001-outbound-content/plan.md#fingerprint-v3) covers name, media type, length, content digest and order, so sending the same files again under one key is a replay.

**Bytes in the content store, facts in PostgreSQL.** Files go through the existing `IContentStore`, encrypted before they are written with a data key that stays wrapped in the database row. A row exists before its object and outlives it, so cleanup never has to list a bucket. Two new roles take uploads (`rystem_email_upload`) and remove content (`rystem_content_retention`, which can only delete).

**Scanning is the tenant's policy and never silently skipped.** `required` is the default. A file is scanned when it is uploaded; a scanner that cannot be reached refuses the upload (`503 scanner_unavailable`). A message accepted while the policy was `off` is scanned before it leaves if the policy became `required` meanwhile, and the handoff is refused in SQL while a verdict is missing. An infected file fails the message as `attachment_rejected`.

**Bounds per organization.** 200 files and 1 GiB staged but not sent (of which one API key: 100 and 512 MiB), 10 GiB retained, 8 uploads at once per process (4 for an organization, 2 for a key), 64 KiB a second at least and 5 minutes for one upload, 15 minutes before a half-received upload is given up. An upload can be referred to for 24 hours (platform setting, 1 to 72).

**The content filter judges what the message says, not the bytes.** It gets text, HTML, subject, sender name and one empty part for every attachment with its name and type ([ADR 0280](0280-content-filtering-of-outgoing-mail.md)). The bytes go to the virus scanner. So an attachment never makes a message skip the check, and 50 MiB never reach rspamd, which would run out of memory or time on them. A refused message is not stored, counted or billed, as before.

**Never whole in memory.** A message with attachments is composed, signed, checked and sent from a private temporary folder (`EmailOutbox:SpoolDirectory`): files encrypted with a key that exists only in memory, without a name once written, removed with the attempt. The composed message is at most 72 MiB; a message without attachments keeps its path and its 128 KiB or 10 MiB bounds. Measured: a message of 71,749,265 bytes (20 files, 50 MiB, all scanned) added at most 199,680 bytes of live managed memory while it was dispatched.

**Time follows size.** With `b` attachment bytes and `m` bytes of the composed message:

| Budget | Value |
| --- | --- |
| Claim lease | 2 min + `b`/262,144 s |
| Preparation (read, scan, sign) | 30 s + 1 s per MiB |
| Handoff lease | 7 min + `b`/32,768 s, the addition at most 6 min |
| Send | the transport's budget + (`m` − 128 KiB) at 64 KiB/s, the addition at most 5 min |

A relay that announces a smaller `SIZE` refuses the message before any content is sent (`message_too_large`). Nothing is retried after the durable handoff, as before.

**Billing** counts accepted recipients. Attachments do not change it.

**Public edge.** The upload route has its own NGINX settings ([upload-proxy.conf](../deploy/nginx/upload-proxy.conf)): no request buffering, its own rate and connection limits, 50 MiB body. The backend raises its request limit to the announced length before anything can refuse, because a refusal that leaves while the file is still arriving otherwise reaches the client as `502`.

**Off unless switched on.** `EmailAttachments:Enabled` needs `ContentStorage:Mode`, a content key and `ConnectionStrings:PostgresEmailUpload`; cleanup runs wherever `ConnectionStrings:PostgresContentRetention` is set, also with attachments off. On Azure the chart has `attachments.enabled` (storage, scanner, cleanup; default off) and `attachments.accept` (default on). `accept: false` is the way back: no new file or reference is taken, queued messages still leave and cleanup continues.

## Where this differs from the specification or plan

| Topic | Specified | Built, and why |
| --- | --- | --- |
| Missing or altered stored content | `permanent_failure` | The unit waits as `content_unreadable` and is tried again until its retry window ends. A wrong key, a volume not yet mounted or a half-restored backup look like damage and are repaired by the operator; a definitive failure would lose the message. |
| Claim and handoff leases | 120 s + size | The additions of the table above, on top of the leases that direct delivery already needed. |
| Send budget | at most 600 s in all | The transport's own budget (60 s for a relay, 6 min for direct delivery) plus at most 5 min. |
| Errors of the send request | `503 content_storage_unavailable`, `storage_capacity_exceeded` | Not produced: a send reads and writes no content, and the quota is enforced where bytes arrive, at upload. |
| Retention and enqueue | the tenant lock first | Retention locks the upload rows and skips locked ones; enqueue locks the same rows. It never waits behind a tenant's sends. |
| Edge body limit | 51 MB | 50 MiB, the same as the backend: a larger body would be refused after the backend's limit and reach the client as `502`. |
| Upload answers | — | `409 upload_unavailable` when the upload is deleted while its file is still arriving; `GET` of a rejected upload shows `scan: "infected"`. |
| Content filter | (not covered) | Judges names and types of attachments, not their bytes (above). |

`attachments` set to `null` or `[]` is the same as leaving it out. More than 20 entries, a repeated ID or an unknown member is `400`.

## After the independent security review

| Finding | Decision |
| --- | --- |
| A completion that committed while its answer was lost led to the file of a ready upload being deleted. | A failed upload removes its file only after the database has said the record is a failed attempt (`rystem_api_key_upload_release` answers 1). With the database unreachable, file and record stay for the cleanup. |
| The 8 upload places of a process were shared by everyone and a slow body held one for 5 minutes, so one API key could block all uploads. | After authentication a key holds at most 2 places and an organization 4 (`429 upload_concurrency_limit`, `Retry-After: 5`). The body has a lowest rate, 64 KiB a second with 15 seconds of patience, counting only the time spent waiting for the caller and banking at most that patience, so bytes sent ahead buy no long silence (`408 upload_too_slow`). Kestrel's own rate, a cumulative average that answers without a code, is turned off on this route once the file is being read. Two organizations together can still hold all 8 places of a process, for as long as they keep sending at the rate. |
| The web dispatcher sent one message at a time, so a slow relay of one organization, now with up to 6 minutes for one message, stalled relay dispatch for everyone. | The web dispatcher makes 8 attempts at once (`EmailOutbox:DispatchConcurrency`), at most 2 of one organization (`EmailOutbox:DispatchPerOrganization`); delivery hosts keep all but one of their workers as the most one organization may hold (`EmailDelivery:PerOrganizationConcurrency`). A claim is told, in a setting of its transaction, which organizations to leave aside; claims of a process are made one at a time, so a share is never exceeded. Signing is queued (`QueuedSigner`), and every attempt keeps its own lease and fence, so nothing is sent twice. The time limits stay: no time-out on lack of progress was added, because a stalled session now holds only its organization's places. The shares are per process; as many slow organizations as fill them (4 for the web dispatcher) still stall it. |
| An `infected` verdict turned `clean` when another queued message scanned the same upload again, and that mail left. | An infected verdict is never overwritten, and a message with infected content fails as `attachment_rejected` without another scan. |
| Workers of the release before, still running while an upgrade turned attachments on, claimed such messages and failed them for good. | `rystem_delivery_claim` gives a message with files only to a caller that asks, in a setting of its transaction (`rystem.claim_files`). Earlier workers do not ask: their claim, function and grants are unchanged and the message waits for a new worker. |
| Azure storage failures that are not a `RequestFailedException` (retries used up, no token, network) escaped: an upload stayed `receiving` and the cleanup stopped. | Every such failure, also one in the middle of a download, is `ContentUnavailableException`, as with S3: `503 content_storage_unavailable` for an upload, a later attempt for cleanup and delivery. |
| A process killed while writing to the local content folder left its `.tmp-*` file for good. | The attachment cleanup and the mail maintenance remove temporary files not written to for an hour. S3 and Azure discard unfinished writes by their own rules. |
| 32 attempts at once could put about 4.6 GiB in a spool of 2 GiB (chart) or 1 GiB (Compose). | An attempt for a message with files first reserves what it will take in the spool, at most 144 MiB, up to `EmailOutbox:SpoolSizeMiB` (default 1024, no more than the file system; 2048 in the chart, whose `emptyDir` the process cannot measure). Attempts wait in turn for 30 seconds, then the unit is put back for 30 seconds without counting an attempt. Concurrency is limited, not refused: small messages are unaffected. A spool below 144 MiB stops the process. The reservation is kept for the whole attempt, although the unsigned copy goes once signed. |
| The staged quota was per organization only: one key could fill it and stop the other keys for up to 72 hours. | One key may hold half of it: 100 files and 512 MiB not yet used by a message (`503 storage_capacity_exceeded`, as for the organization). Two keys can still fill it together. The 10 GiB of stored files stays per organization: it is content of accepted messages, not something a key can hold back by not sending. |
| From the client SDK review: the public edge refused a fifth upload from one address with `429` without `Retry-After`. | The public edge adds `Retry-After: 5` to every `429` and `503` it makes itself, and to one of the application that lacks it, without doubling one that is there. The application already sent it on every refusal of an upload. |

## After the delivery review

The race between a claim and its commit is in [ADR 0261](0261-relay-delivery-units.md).

| Finding | Decision |
| --- | --- |
| Eight stored messages of 10 MiB at once under a 768 MiB limit; a process killed during a handoff leaves messages `uncertain`. | Measured in a test harness with the real reader, signer and transport: a message in progress takes some 40 to 50 MiB; 8 at once add about 350 MiB with a 576 MiB heap limit (what 768 MiB gives) and 600 MiB without a limit. All were sent, but with little room. The chart now gives the dispatcher 1536 MiB. No cap on the bytes in progress: the limit is enough for the default of 8, and whoever raises the concurrency raises it too. |
| Waiting for the spool, a sending address and preparation, with 80 seconds up to the fence, could outlast the claim's lease of about two minutes: an attempt was consumed. | No renewal, which would need a database function: every step before the handoff is bounded by what is left of the lease, less 10 seconds to write back. With less than half the fence's usual time left (30 seconds for a relay, 40 direct), or when that end cuts the way to the fence short, the unit goes back without an attempt counted and waits 30 seconds. After the fence the session has the time it had before. The service repeats the database's lease rule (2 minutes and a second for each 256 KiB of files); a test holds the two together. |
| A unit waiting behind other signatures used its preparation time and was recorded as `signing_unavailable`, consuming an attempt. | The turn at the signer is taken first, waiting at most 30 seconds; without it the unit goes back without an attempt counted. The signature then has its own preparation time. |
| Attempts already waiting for their turn to claim could claim and send after the stop had begun. | They look at the stop when they get their turn and claim nothing. A claim already being made finishes and is delivered within the drain time. |

## Rejected

- Files as base64 in the send request: the whole message would be in memory and the JSON limit would have to be 70 MiB.
- Sending attachment bytes to the content filter: rspamd does not judge what is inside most files, and large or odd ones exhaust it.
- Scanning only at dispatch: the sender would learn nothing, and an accepted message would fail later.
- Spooling plaintext, or re-reading the content store for every pass: the first puts customers' files on a node's disk, the second risks signing other bytes than those sent.

## Consequences and limits

- A message of 50 MiB of files is about 70 MiB on the wire. Many relays and receiving servers refuse it (`message_too_large` or a `5.3.4` answer).
- With the scanner's limits ([malware scanning](../docs/malware-scanning.md): `MaxScanSize 200M`, `AlertExceedsMax yes`) a small archive that unpacks to more than that is reported as infected.
- A file found infected when the message is dispatched stays, encrypted, until the message's content is erased. Its upload is `rejected` and cannot be used again.
- Database backups hold the wrapped data keys, so a deletion is complete only when the backups expire. Without the content key stored files cannot be read.
- Every upload and send counts against the 30 requests a minute of one source: a message with 20 files takes 21 requests.
- The concurrency and time bounds are per process, not for the installation.
- The upload, dispatch and delivery pods hold the content key and reach the scanner; the portal learns only whether a scanner is configured; the cleanup pod can delete objects and has no key.
- Upgrading needs the migration (schemas 77 to 79), the role scripts again and two new passwords, and application and workers restarted together.
- Not built: resumable upload, inline images, downloads. The content store and the scanner were tried against SeaweedFS, Azurite and a local clamd, not against Azure Blob Storage, Amazon S3, signature updates over time, a real relay with large messages or under load (tasks T110 to T114).
