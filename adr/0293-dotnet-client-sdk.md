# ADR 0293 — .NET client SDK

Status: accepted. Feature [010](../specs/010-client-sdk/spec.md). Guide: [.NET client SDK](../docs/dotnet-sdk.md).

## Context

Applications call the public API over REST. What is easy to get wrong there costs mail or trust: repeating a send whose answer was lost, the two steps of an attachment, telling a refusal from a doubt, and checking a webhook signature. The server side of all four exists ([0041](0041-email-submission-contract.md), [0272](0272-mail-event-outbox.md), [0281](0281-signed-webhooks.md), [0282](0282-attachments.md)).

## Decision

**A library of its own contract.** `Rystem.CommunicationServices.Client`, `net10.0`, one dependency (`Microsoft.Extensions.Http`), no server project. Wire types are written by hand and read tolerantly: unknown members are ignored, an unknown value is `Unknown` beside its text. What keeps them true are tests against the real service and its OpenAPI description, and an approved copy of the public surface. Public types are classes, not records, so that `ToString()` shows no value.

**Retries belong to the client, not to a handler.** A send has its idempotency key before the first attempt and its bytes are written once; every attempt is the same request. Network failures, timeouts, unreadable successes, `408`, `429`, `500`, `502`, `503`, `504` and `409 upload_in_progress` are retried, 4 times in 5 minutes, never sooner than `Retry-After`, and not at all when it is longer than the caller accepts. An error says `MayHaveBeenAccepted` when any attempt may have arrived without a definitive refusal; once true it stays true. A connection never made, a `4xx` other than `408`, and a `503` naming a check or store that did not answer are definitive. Nothing is sent again because of a delivery status.

**Attachments are part of the send.** Every source is read once before anything is sent and streamed afterwards from a new stream, the digest checked before the last piece leaves. The upload key is `u.` + SHA-256 of the message key, a line feed and the position: a repeated operation, also after a restart, finds its finished uploads. `upload_unavailable` is answered by uploading once more under the same keys, `attachment_scan_required` once more under keys ending `.scan`. The service recognizes a message by its files, not their upload IDs, so neither makes a second message.

**Credentials.** Only `https`. The handlers the package creates follow no redirect; a redirect followed by a caller's handler is reported, recognized by the credential .NET removes when it follows one, so that a handler that only rewrites addresses is not mistaken. An operation keeps the API key it started with. Exception texts hold status and code only.

**Webhook failures look alike.** One exception and one text whatever was wrong.

**Version and publication.** `0.x`, numbered apart from the service. The package carries XML documentation, a README whose sample is compiled and run from a local feed, symbols and SourceLink. It is **not published** and grants **no license**: `LICENSE.txt` says so until the owner decides (OQ-028).

## Not chosen

- A client generated from the OpenAPI description: awkward types, and uploads, retries and doubt would be written by hand anyway.
- A resilience library or handler for retries: it cannot tell what may have been accepted, and would wrap requests that must not be repeated.
- Buffering a stream that cannot be read again: memory without a bound. The caller gives a source that can be asked again.
- A queue or store in the client: an application that must survive a restart stores its idempotency key.

## Consequences

- A new error code or value in the public API fails the SDK tests until the client knows it; released clients report it as unknown.
- The derivation of upload keys is a compatibility promise between versions of the client.
- The client refuses more than 20 attachments itself, the published `maxItems`; sizes and lower limits are the server's to judge.
- A message with many files meets the request rate of its source (30 a minute) and waits.
- With an `HttpClient` of the caller, its timeout, redirect setting and header logging are the caller's.
