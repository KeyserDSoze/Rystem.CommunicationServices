# ADR 0293 — .NET client SDK

Status: accepted. Feature [010](../specs/010-client-sdk/spec.md). Guide: [.NET client SDK](../docs/dotnet-sdk.md).

## Context

Applications call the public API over REST. What is easy to get wrong there costs mail or trust: repeating a send whose answer was lost, the two steps of an attachment, telling a refusal from a doubt, and checking a webhook signature. The server side of all four exists ([0041](0041-email-submission-contract.md), [0272](0272-mail-event-outbox.md), [0281](0281-signed-webhooks.md), [0282](0282-attachments.md)).

## Decision

**A library of its own contract.** `Rystem.CommunicationServices.Client`, `net10.0`, one dependency (`Microsoft.Extensions.Http`), no server project. Wire types are written by hand and read tolerantly: unknown members are ignored, an unknown value is `Unknown` beside its text. What keeps them true are tests against the real service and its OpenAPI description, and an approved copy of the public surface. Public types are classes, not records, so that `ToString()` shows no value.

**Retries belong to the client, not to a handler.** A send has its idempotency key before the first attempt and its bytes are written once; every attempt is the same request. Network failures, timeouts, unreadable successes, `408`, `429`, `500`, `502`, `503`, `504` and `409 upload_in_progress` are retried, 4 times in 5 minutes, never sooner than `Retry-After`, and not at all when it is longer than the caller accepts. An error says `MayHaveBeenAccepted` when any attempt may have arrived without a definitive refusal; once true it stays true. A connection never made, a `4xx` other than `408`, and a `503` naming a check or store that did not answer are definitive. Nothing is sent again because of a delivery status.

**No second retry layer.** A handler that retries below the client hides attempts: a stored message can then be reported as not accepted. The registration removes the handlers of `Microsoft.Extensions.Http.Resilience` from this client after all other configuration, since applications add them to every client. For layers it cannot remove: a request whose body was written more than once stays in doubt, whatever else the pipeline throws is reported with the key and in doubt and is not retried, and every write of a body reads a new source.

**The message is what it was when the send was called.** It is written to bytes before the first wait; only the upload IDs are added afterwards.

**Attachments are part of the send.** Every source is read once before anything is sent and streamed afterwards from a new stream for each write, the digest checked before the last piece leaves. The upload key is `u.` + SHA-256 of the message key, a line feed and the position: a repeated operation, also after a restart, finds its finished uploads. `upload_unavailable` is answered by uploading once more under the same keys, `attachment_scan_required` once more under keys ending `.scan`. The service recognizes a message by its files, not their upload IDs, so neither makes a second message.

**Upload places.** One client has at most `UploadConcurrency` upload requests in progress, 1 or 2, because the service takes no more from one API key ([0282](0282-attachments.md)); a higher number counts as 2 rather than being refused. Waiting for a place does not count against the operation's time. A `429` to an upload that names no code, or `upload_concurrency_limit`, is waited for about 5, 10 and 20 seconds, never less than `Retry-After`: a place frees only when a whole file has arrived.

**Sends with files take turns.** At most `UploadConcurrency` sends with files are in progress in one client. An upload counts against the quota of the key (100 files, 512 MiB) until a message names it; many sends uploading two at a time would fill the quota with none of them complete. The price is throughput: a slow or waiting send holds its turn.

**Once more, not four times.** `upload_too_slow` and `storage_capacity_exceeded` get one more attempt in a call: a stall may have passed or other sends may have used their files, and otherwise more attempts only cost time and, for a slow file, bandwidth. The other refusals of an upload are temporary by nature and keep the normal attempts.

**A refusal during a body may not be seen.** The service answers `408` while the file is still being sent and closes the connection; .NET's HTTP/1.1 client then reports the broken write and not the answer. The client cannot recover it and treats it as the broken connection it is, which is safe to repeat with the same key and bytes. `UploadTooSlow` is therefore seen only when the answer gets through. The alternative, HTTP/2, depends on the edge and the handler and was not taken.

**Credentials.** Only `https`. Automatic redirects are turned off on the handlers the package creates and on those it is given, in the registration and in the constructor that takes a handler. A redirect followed by a handler the client cannot reach is reported, recognized by the credential .NET removes when it follows one, so that a handler that only rewrites addresses is not mistaken. An operation keeps the API key it started with. One registration holds one key: a second one throws instead of replacing it. Exception texts hold status and code only.

**Error codes keep their numbers.** A new one takes the next number, wherever it is listed.

**Webhook failures look alike.** One exception and one text whatever was wrong.

**Version and publication.** `0.x`, numbered apart from the service. The package carries XML documentation, a README whose sample is compiled and run from a local feed, symbols and SourceLink. It is under the **MIT license** (owner, 2026-12-28), which covers the client library only, not the service. It is **not published** until the owner decides (OQ-028).

## Not chosen

- A client generated from the OpenAPI description: awkward types, and uploads, retries and doubt would be written by hand anyway.
- A resilience library or handler for retries: it cannot tell what may have been accepted, and would wrap requests that must not be repeated.
- Buffering a stream that cannot be read again: memory without a bound. The caller gives a source that can be asked again.
- A queue or store in the client: an application that must survive a restart stores its idempotency key.
- A constructor taking an `HttpClient`: its handler cannot be reached, so a client that follows redirects, the default, could not be stopped from handing a message to another host.

## Consequences

- A new error code or value in the public API fails the SDK tests until the client knows it; released clients report it as unknown.
- The derivation of upload keys is a compatibility promise between versions of the client.
- The client refuses more than 20 attachments itself, the published `maxItems`; sizes and lower limits are the server's to judge.
- A message with many files meets the request rate of its source (30 a minute) and waits.
- A resilience handler cannot be used with this client; timeouts and attempts are its options.
- A handler given to the client has its redirect setting changed, also for whoever else uses it.
