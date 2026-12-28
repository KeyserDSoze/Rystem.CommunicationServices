# Implementation Plan: .NET client SDK

**Branch**: `main` | **Feature Directory**: `specs/010-client-sdk` | **Date**: 2026-12-24, updated 2026-12-28 | **Spec**: [spec.md](./spec.md) | **Decisions**: [ADR 0293](../../adr/0293-dotnet-client-sdk.md)

## Summary

A small client library over the public REST API with safe retries, staged uploads and webhook verification. The feature is not part of the MVP. All its phases are implemented (0.1.0, not published).

## Technical Context

**Language/Version**: C#; library targets `net10.0`, tests target `net11.0`; SDK selected by `global.json`
**Primary Dependencies**: `System.Net.Http`, `System.Text.Json` (documents read by hand, no reflection), `Microsoft.Extensions.Http`
**Storage**: None
**Testing**: xUnit with fake handlers; contract tests against `WebApplicationFactory<Program>` with PostgreSQL (`TEST_POSTGRES`); local-feed package test
**Target Platform**: Any platform running the target framework; no native code
**Project Type**: Class library published as a NuGet package
**Performance/Scale**: Under 16 MiB extra live memory for a 50 MiB attachment set (measured: about 0.25 MiB)
**Constraints**: HTTPS only, no redirects, no secrets or payload in diagnostics, idempotent retries, tolerant reading

## Constitution Check

- [x] Domain boundaries are preserved: the library depends on no server project.
- [x] TDD and integration coverage are planned.
- [x] Tenant identity comes only from the API key; the client sends no tenant ID.
- [x] Payload and secret privacy are tested.
- [x] Uncertain outcomes are surfaced, never silently resent.
- [x] Docs and compatibility statements are part of each release.

## Design and Research

### Public surface

The approved surface is `tests/sdk/Client.Tests/PublicApi.approved.txt`; a change to it fails the tests until approved.

```csharp
namespace Rystem.CommunicationServices.Client;

public interface IRystemEmailClient
{
    Task<SendReceipt> SendAsync(EmailMessage message, CancellationToken ct = default);
    Task<MessageStatus> GetStatusAsync(Guid messageId, CancellationToken ct = default);
    Task<EmailEventPage> GetEventsAsync(Guid messageId, int after = 0, int limit = 100, CancellationToken ct = default);
}

public interface IRystemUploadClient
{
    Task<StagedUpload> UploadAsync(UploadSender sender, EmailAttachment attachment, string idempotencyKey, CancellationToken ct = default);
    Task<StagedUpload?> GetUploadAsync(Guid uploadId, CancellationToken ct = default);
    Task<bool> DeleteUploadAsync(Guid uploadId, CancellationToken ct = default);
}

public sealed class RystemWebhookVerifier   // Verify / TryVerify(header lookup, raw body) -> EmailEvent
public static class IdempotencyKey { public static string New(); }
```

`EmailMessage` takes either inline content or an `EmailTemplate(Id, Version?, Variables)` with variables as a `JsonObject`; `SendReceipt.TemplateVersion` is set for templated sends. Attachments are `EmailAttachment.FromFile`, `FromBytes`, `FromStream` or `FromUpload`. The server computes replay over the canonical request, so a resend after a restart matches regardless of JSON member order.

`RystemApiException` carries `StatusCode`, `ErrorCode` and `Code`, `RetryAfter`, `IdempotencyKey`, `MayHaveBeenAccepted`, `Variable` for template variable errors, `MaximumRecipients`, `Window` and, for attachments, `AttachmentIndex`; a cancelled send or upload throws `RystemOperationCanceledException`. Registration: `services.AddRystemEmailClient(o => { ... })`, once; without it, `new RystemEmailClient(options)` or `new RystemEmailClient(handler, options)`. The API key can come from a delegate so it can rotate; a new key starts a new idempotency space, so an operation keeps the key it started with.

### Retry and idempotency

- The request body is serialized once and reused; attempts differ only in transport. A send that uploads again (a reference the service no longer accepts) writes it again with the new upload IDs under the same message key.
- `MayHaveBeenAccepted` is true when any attempt may have reached the server without a definitive refusal.
- Retry logic lives in the client, not in a `DelegatingHandler`, so it never wraps non-idempotent caller requests. The registration removes resilience handlers from the client; for other layers, a body written more than once keeps the doubt and their exceptions are wrapped with the key.
- One client shares at most two upload places over all its calls, what the service takes from one API key, and lets as many sends with files run at once.
- Upload keys: `u.` + hex SHA-256 of message key, line feed, zero-based position, within the server's 128-character alphabet. After a restart the same operation reuses finished uploads; because the server fingerprint covers content, not upload IDs, re-uploading after expiry still returns the original message.

### Errors

Map by status first and `code` second; tolerate empty and non-JSON bodies; read at most 64 KiB of an error and 1 MiB of a success. Enumerations are open: an `Unknown` member plus the raw string.

### Webhook verification

`new RystemWebhookVerifier(secrets, tolerance?, timeProvider?).Verify(header, rawBody)` with no web framework dependency. It follows feature 003's [webhook request format](../003-events-webhooks/spec.md#webhook-request-format), compatible with Standard Webhooks `v1`, and returns the typed envelope (`specVersion`, `id`, `type`, `occurredAt`, `tenantId`, `data`), ignoring unknown properties; an unsupported `specVersion` is refused. The body is limited to 8 KiB by the server; the helper rejects more than 64 KiB.

### Versioning and packaging

Version set in the project file, independent of the server. Deterministic build without paths of the machine, SourceLink, `snupkg`, XML documentation (missing documentation is a warning, and warnings are errors), README and license file in the package, public API snapshot test. CI packs and installs it on validation tags; publishing is a manual, separately authorized step.

### Project paths

```text
src/sdk/Rystem.CommunicationServices.Client/
  Rystem.CommunicationServices.Client.csproj, README.md, LICENSE.txt
  RystemEmailClient.cs, IRystemEmailClient.cs, RystemClientOptions.cs, ClientSettings.cs, ServiceCollectionExtensions.cs
  ServiceTransport.cs, RequestJson.cs, ResponseJson.cs, IdempotencyKey.cs
  Messages.cs, Status.cs, Events.cs, Errors.cs, Uploads.cs, Attachments.cs, Webhooks.cs
tests/sdk/Client.Tests/
docs/dotnet-sdk.md
tools/sdk/check-package.sh, inspect_package.py
```

**Structure Decision**: New `src/sdk` and `tests/sdk` folders in the existing solution; no server project reference from the library.

## Phases

1. Project skeleton and public surface guard.
2. Send, status and errors.
3. Safe retries.
4. Packaging and first release.
5. Uploads and attachments (needs feature 001 phases 8–13).
6. Webhook verification (format from feature 003).

The mailbox client is not planned until feature 008 publishes its API.

## Risks and Rollback

- A server contract change can break released clients; contract tests run in the same CI, and servers keep changes additive.
- A client bug in retries can duplicate mail only if it changes the key; tests assert key and body equality across attempts.
- Published NuGet versions cannot be replaced; unlist and release a fix.
- Ingress limits (30 requests per minute per address) make many attachments slow; document it and honor `Retry-After`.

## Complexity Tracking

| Exception | Reason | Simpler alternative rejected because |
|---|---|---|
| Own retry loop | Needs key and body stability and `MayHaveBeenAccepted`. | A generic resilience handler cannot express these and adds a dependency. |
| Hand-written wire types | Small surface, tolerant reading, no server reference. | Generated clients expose awkward types and do not handle uploads or retries safely. |
