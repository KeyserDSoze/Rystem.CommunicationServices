# .NET client SDK

`Rystem.CommunicationServices.Client` is the .NET client of the [public email API](public-email-api.md) ([specification 010](../specs/010-client-sdk/spec.md), [ADR 0293](../adr/0293-dotnet-client-sdk.md)). The library is in `src/sdk/Rystem.CommunicationServices.Client` and references no server project; its tests, in `tests/sdk/Client.Tests`, run it against the real service.

How to use it is in the [README of the package](../src/sdk/Rystem.CommunicationServices.Client/README.md), which travels inside the package.

## Package

| | |
| --- | --- |
| ID, version | `Rystem.CommunicationServices.Client`, `0.1.0`; independent of the service and `0.x` while the surface may change |
| Framework, dependency | `net10.0` (AOT compatible); `Microsoft.Extensions.Http` only |
| Contents | assembly, XML documentation, README, license file; symbols (`.snupkg`) with SourceLink |
| License | MIT, for the client library only; the text is in `LICENSE.txt` |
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
| `OperationTimeout` | 5 min | one call with all its retries, without the time it waits for an upload place |
| `MaxAttempts` | 4 | 1 to 10 |
| `MaxRetryAfter` | 120 s | a longer `Retry-After` is left to the caller |
| `UploadConcurrency` | 2 | 1 or 2, a higher number counting as 2; uploads in progress at once, and sends with files at once, over all the calls of one client |

`AddRystemEmailClient` registers one client, with one API key, over `IHttpClientFactory` and returns its `IHttpClientBuilder`, for a proxy, a client certificate or a handler of yours. A second registration throws. After all other configuration of that client:

- the handlers of `Microsoft.Extensions.Http.Resilience` are removed from it, also those of `ConfigureHttpClientDefaults` (.NET Aspire adds them to every client). They would multiply the attempts and hide them, and the client could no longer say what may have been accepted;
- automatic redirects are turned off on the primary handler, when it is a `SocketsHttpHandler` or `HttpClientHandler`, also behind `DelegatingHandler`s.

Without dependency injection, `new RystemEmailClient(handler, options)` takes a handler of yours, which you keep and dispose; its redirects are turned off the same way, and it is refused when it follows redirects and has been used already. There is no constructor taking an `HttpClient`: the client could not reach its handler. A handler of another kind must not follow redirects itself; a redirect it followed is reported as an error.

Any other retry layer (your own, or `Microsoft.Extensions.Http.Polly`) stays where you put it: do not add one. A request whose body it wrote more than once stays in doubt, which covers handlers that send the same content again, not copies of it.

The client writes no logs of its own; the logging of `IHttpClientFactory` shows method, address and status, with every header value redacted. Addresses contain message and upload identifiers, never recipients, content or keys.

## Retries and doubt

| Answer | Retried | `MayHaveBeenAccepted` |
| --- | --- | --- |
| no connection (name, connect, TLS, proxy) | yes | unchanged: nothing was sent |
| connection lost, time out, unreadable success | yes | true |
| 408, 500, 502, 504, 503 without a code | yes | true |
| 429 | yes, unless `Retry-After` is longer than accepted | unchanged |
| 503 `content_check_unavailable`, `scanner_unavailable`, `content_storage_unavailable` | yes | unchanged: nothing was stored |
| 503 `storage_capacity_exceeded` | once | unchanged: nothing was stored |
| 408 `upload_too_slow` | once | unchanged: nothing was stored |
| 409 `upload_in_progress` | yes | unchanged |
| any other status, redirects included | no | unchanged |
| any other exception thrown in the HTTP pipeline | no | true |
| whatever answered, a body the pipeline wrote more than once | as above | true |

Doubt is sticky: once one attempt of a send may have arrived, a later refusal does not clear it. It is the doubt of one call: a repeated send that fails at an upload says false although an earlier call with the same key may have been accepted. The waits are about 1, 2 and 4 seconds with some spread, never less than `Retry-After`; an upload refused for want of a place (`429` `upload_concurrency_limit`, or a `429` without a code) waits about 5, 10 and 20 seconds. "Once" means one more attempt in the whole call: a full quota or a slow link rarely changes by itself.

The message is read into bytes before the send first waits, so lists and variable objects can be reused at once.

Sending again with the same idempotency key and the same content is safe while the service keeps the message (90 days after it finished) and with the same API key. After that, or after rotating the key, it is a new message. The client never sends a message again because its status is `uncertain` or `failed`.

## Attachments

1. The client reads every source once, before anything is sent: an empty or unreadable file stops the operation there.
2. Each file is uploaded with `Expect: 100-continue` under the key `u.` + SHA-256 (hexadecimal) of the message key, a line feed and the position from 0. A client has at most `UploadConcurrency` upload requests in progress, over all its calls; a place is not held between attempts. Every time the body is written it is read from a new stream of the source, and its digest checked before the last piece leaves.
3. The message names the uploads in order. `upload_unavailable` makes the client upload once more with the same keys, `attachment_scan_required` once more with `.scan` appended to them; then the message is sent again with the same message key.

An international sender domain travels in the `Rystem-From` header in its ASCII form.

The service fingerprints the files of a message (name, media type, length, digest), not their upload identifiers, so a send repeated after a restart, or after the uploads expired, is still answered as a duplicate. Upload keys depend only on the message key and the position: the same message key with other files is `idempotency_conflict`.

One upload request has `RequestTimeout` plus the time of its bytes at 64 KiB a second, at most `UploadTimeout`.

### Upload limits of the service

| Limit | What the service answers | What the client does |
| --- | --- | --- |
| 2 uploads at once for one API key, 4 for an organization | `429` `upload_concurrency_limit`, `Retry-After: 5` | has at most 2 uploads in progress; waits when others hold the places |
| at the edge, 4 at once and 5 new a second from one address, 16 and 20 in all | `429` without a code, `Retry-After: 5` | the same waits |
| a file at 64 KiB a second or more, silent no longer than 15 s | `408` `upload_too_slow`, then the connection closes | tries once more; see below |
| 5 minutes for one upload | `503` without a code | retries like any other `503`, within `OperationTimeout` |
| 100 files or 512 MiB of one key that no message has used (200 files or 1 GiB of an organization), 10 GiB stored | `503` `storage_capacity_exceeded`, `Retry-After: 60` | tries once more after the wait |

- **Several processes with one API key** share its 2 places and its quota. Use one client in each and expect waits, or give each process its own key.
- **Sends with files** take turns, two at a time, so that uploads made in advance do not fill the quota while no message is complete. Sends without files do not wait.
- **A slow upload may show no code.** The service answers `408` while the file is still being sent, and closes the connection. .NET then often reports only the broken connection: the client retries it like any other, up to `MaxAttempts`, and the error has no status and `ErrorCode` `None`. It is reproduced against the service without its edge. If files fail this way, check the source of the attachment and the link: set `UploadConcurrency` to 1 below about 1 Mbit/s.
- A message naming a file found infected, also through another message that used it, ends as `failed` with `attachment_rejected`. A message with files may stay `pending` longer.

## Webhooks

`RystemWebhookVerifier` implements the [webhook request format](../specs/003-events-webhooks/spec.md#webhook-request-format): the three headers once each, `webhook-timestamp` within 300 seconds (configurable), an HMAC-SHA256 `v1` entry for one of the secrets compared in constant time, `specVersion` 1 and the body `id` equal to `webhook-id`. Every failure is the same `RystemWebhookVerificationException`. It needs no web framework: the headers are read through a function.

The request body must be the received bytes. In ASP.NET Core read `request.Body` as in the [package README](../src/sdk/Rystem.CommunicationServices.Client/README.md#webhooks), without model binding, and keep the limit: the address is anonymous, and the sample stops reading after 16 KiB (the service sends at most 8). Remember `EmailEvent.Id` and act on each event once: a delivery is retried for about three days, and an administrator can send events of the last 30 days again. `Recipient` is personal data: it is present only for an endpoint that asked for it.

The same types come from `GetEventsAsync`, so the two can fill one inbox.

## Checking a change

```bash
# PostgreSQL 17 as for the backend tests (max_locks_per_transaction = 256).
export TEST_POSTGRES='Host=localhost;Port=5432;Database=rystem_test;Username=rystem;Password=rystem_test'
dotnet test tests/sdk/Client.Tests -c Release
# Packs, inspects, installs from a local feed, compiles the sample of the README and runs it over TLS.
bash tools/sdk/check-package.sh
```

The check also refuses a package whose assembly or symbols carry a path of the checkout: the project builds Release with `ContinuousIntegrationBuild` when it is in the repository, so the documented `dotnet pack` needs no option.

A change of the public surface fails `PublicApiTests` until `tests/sdk/Client.Tests/PublicApi.approved.txt` is replaced with the received file it names; review that diff as the API change. A change of the server's OpenAPI description or error codes fails the contract tests until the client knows them.
