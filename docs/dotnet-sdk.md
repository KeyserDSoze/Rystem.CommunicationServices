# .NET client SDK

`Rystem.CommunicationServices.Client` is the .NET client of the [public email API](public-email-api.md) ([specification 010](../specs/010-client-sdk/spec.md), [ADR 0293](../adr/0293-dotnet-client-sdk.md)). The library is in `src/sdk/Rystem.CommunicationServices.Client` and references no server project; its tests, in `tests/sdk/Client.Tests`, run it against the real service.

How to use it is in the [README of the package](../src/sdk/Rystem.CommunicationServices.Client/README.md), which travels inside the package.

## Package

| | |
| --- | --- |
| ID, version | `Rystem.CommunicationServices.Client`, `0.1.0`; independent of the service and `0.x` while the surface may change |
| Framework, dependency | `net10.0` (AOT compatible); `Microsoft.Extensions.Http` only |
| Contents | assembly, XML documentation, README, license file; symbols (`.snupkg`) with SourceLink |
| License | **none granted yet** (OQ-028); `LICENSE.txt` says so |
| Published | **no**. It is built from the repository |

To use it before publication:

```bash
dotnet pack src/sdk/Rystem.CommunicationServices.Client -c Release -o /path/to/feed
dotnet add package Rystem.CommunicationServices.Client --source /path/to/feed
```

## Options

| Option | Default | |
| --- | --- | --- |
| `BaseAddress` | required | `https` only, without user information, query or fragment; a path prefix is allowed |
| `ApiKey` or `ApiKeyProvider` | one is required | the provider is asked once for each operation |
| `RequestTimeout` | 30 s | one request |
| `UploadTimeout` | 5 min | the longest one upload request |
| `OperationTimeout` | 5 min | one call with all its retries |
| `MaxAttempts` | 4 | 1 to 10 |
| `MaxRetryAfter` | 120 s | a longer `Retry-After` is left to the caller |
| `UploadConcurrency` | 2 | 1 to 8 |

`AddRystemEmailClient` registers one client over `IHttpClientFactory` and returns its `IHttpClientBuilder`, for a proxy, a client certificate or a handler of yours. With an `HttpClient` you build yourself, redact `Authorization`, `Rystem-From` and `Rystem-File-Name` in its logging. A replaced primary handler must not follow redirects, and no second layer of retries that changes the request should be added. The client writes no logs of its own; the logging of `IHttpClientFactory` shows method, address and status, with every header value redacted. Addresses contain message and upload identifiers, never recipients, content or keys.

## Retries and doubt

| Answer | Retried | `MayHaveBeenAccepted` |
| --- | --- | --- |
| no connection (name, connect, TLS, proxy) | yes | unchanged: nothing was sent |
| connection lost, time out, unreadable success | yes | true |
| 408, 500, 502, 504, 503 without a code | yes | true |
| 429 | yes, unless `Retry-After` is longer than accepted | unchanged |
| 503 `content_check_unavailable`, `scanner_unavailable`, `content_storage_unavailable`, `storage_capacity_exceeded` | yes | unchanged: nothing was stored |
| 409 `upload_in_progress` | yes | unchanged |
| any other status, redirects included | no | unchanged |

Doubt is sticky: once one attempt of a send may have arrived, a later refusal does not clear it. The waits are about 1, 2 and 4 seconds with some spread, never less than `Retry-After`.

Sending again with the same idempotency key and the same content is safe while the service keeps the message (90 days after it finished) and with the same API key. After that, or after rotating the key, it is a new message. The client never sends a message again because its status is `uncertain` or `failed`.

## Attachments

1. The client reads every source once, before anything is sent: an empty or unreadable file stops the operation there.
2. Each file is uploaded with `Expect: 100-continue`, at most `UploadConcurrency` at once, under the key `u.` + SHA-256 (hexadecimal) of the message key, a line feed and the position from 0. The body is streamed from a new stream and its digest checked before the last piece leaves.
3. The message names the uploads in order. `upload_unavailable` makes the client upload once more with the same keys, `attachment_scan_required` once more with `.scan` appended to them; then the message is sent again with the same message key.

The service fingerprints the files of a message (name, media type, length, digest), not their upload identifiers, so a send repeated after a restart, or after the uploads expired, is still answered as a duplicate. Upload keys depend only on the message key and the position: the same message key with other files is `idempotency_conflict`.

One upload request has `RequestTimeout` plus the time of its bytes at 256 KiB a second, at most `UploadTimeout`.

## Webhooks

`RystemWebhookVerifier` implements the [webhook request format](../specs/003-events-webhooks/spec.md#webhook-request-format): the three headers once each, `webhook-timestamp` within 300 seconds (configurable), an HMAC-SHA256 `v1` entry for one of the secrets compared in constant time, `specVersion` 1 and the body `id` equal to `webhook-id`. Every failure is the same `RystemWebhookVerificationException`. It needs no web framework: the headers are read through a function.

The request body must be the received bytes. In ASP.NET Core read `request.Body` as in the [package README](../src/sdk/Rystem.CommunicationServices.Client/README.md#webhooks), without model binding, and limit its size (`RequestSizeLimit` or `MaxRequestBodySize`). Remember `EmailEvent.Id` and act on each event once: a delivery is retried for about three days, and an administrator can send events of the last 30 days again. `Recipient` is personal data: it is present only for an endpoint that asked for it.

The same types come from `GetEventsAsync`, so the two can fill one inbox.

## Checking a change

```bash
# PostgreSQL 17 as for the backend tests (max_locks_per_transaction = 256).
export TEST_POSTGRES='Host=localhost;Port=5432;Database=rystem_test;Username=rystem;Password=rystem_test'
dotnet test tests/sdk/Client.Tests -c Release
# Packs, inspects, installs from a local feed, compiles the sample of the README and runs it over TLS.
bash tools/sdk/check-package.sh
```

A change of the public surface fails `PublicApiTests` until `tests/sdk/Client.Tests/PublicApi.approved.txt` is replaced with the received file it names; review that diff as the API change. A change of the server's OpenAPI description or error codes fails the contract tests until the client knows them.
