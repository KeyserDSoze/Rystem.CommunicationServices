# Rystem.CommunicationServices.Client

.NET client of the public email API of [Rystem Communication Services](https://github.com/KeyserDSoze/Rystem.CommunicationServices): send inline or templated messages with attachments, read their status and events, verify webhooks, and retry safely without sending twice. It targets `net10.0` and depends only on `Microsoft.Extensions.Http`.

## Send a message

<!-- sample -->
```csharp
using Rystem.CommunicationServices.Client;

using var client = new RystemEmailClient(new RystemClientOptions
{
    BaseAddress = new Uri(Environment.GetEnvironmentVariable("RYSTEM_URL")!),
    ApiKey = Environment.GetEnvironmentVariable("RYSTEM_API_KEY")
});

var receipt = await client.SendAsync(new EmailMessage
{
    SenderId = Guid.Parse(Environment.GetEnvironmentVariable("RYSTEM_SENDER_ID")!),
    From = Environment.GetEnvironmentVariable("RYSTEM_FROM")!,
    To = ["someone@example.org"],
    Subject = "Hello",
    TextBody = "Sent with the Rystem email client."
});

var status = await client.GetStatusAsync(receipt.MessageId);
Console.WriteLine($"{receipt.MessageId} {status.State}");
```

The sender ID and the API key are given by the administrator of your organization. The address must be `https`.

With dependency injection:

```csharp
services.AddRystemEmailClient(options =>
{
    options.BaseAddress = new Uri("https://mail.example.com");
    options.ApiKeyProvider = async cancellationToken => await secrets.ReadAsync("mail-key", cancellationToken);
});
// Then ask for IRystemEmailClient. It is one instance, safe to use from any thread.
```

It registers one client with one API key; calling it twice throws. The client retries by itself, so the handlers of `Microsoft.Extensions.Http.Resilience` are removed from it, also those added to every client with `ConfigureHttpClientDefaults` (as the service defaults of .NET Aspire do). Other handlers stay, and automatic redirects are turned off.

Without dependency injection, a proxy or a client certificate goes into a handler of your own, `new RystemEmailClient(handler, options)`. You keep and dispose the handler; the client turns its automatic redirects off.

## Templates and unsubscribe

```csharp
var receipt = await client.SendAsync(new EmailMessage
{
    SenderId = senderId,
    From = "billing@example.com",
    To = ["ada@example.org"],
    Template = new EmailTemplate(templateId) { Variables = new JsonObject { ["name"] = "Ada" } },
    Unsubscribe = EmailUnsubscribe.Hosted,
    IdempotencyKey = "invoice-4711"
});
// receipt.TemplateVersion is the version that was rendered.
```

A message has either a subject with bodies or a template.

## Attachments

```csharp
var receipt = await client.SendAsync(new EmailMessage
{
    SenderId = senderId,
    From = "billing@example.com",
    To = ["ada@example.org"],
    Subject = "Your invoice",
    TextBody = "The invoice is attached.",
    IdempotencyKey = "invoice-4711",
    Attachments =
    [
        EmailAttachment.FromFile("invoice.pdf", "application/pdf"),
        EmailAttachment.FromBytes("terms.txt", terms, "text/plain"),
        EmailAttachment.FromStream("lines.csv", cancellationToken => blob.OpenReadAsync(cancellationToken), "text/csv")
    ]
});
```

- Up to 20 files. Each is read once to measure it and then streamed to the service; the client does not hold it in memory. A source returns a new stream, from the start, every time it is asked; a file that changes meanwhile fails the send.
- Upload keys follow from the message's idempotency key and the position of the file. Repeating the same send with the same key reuses the uploads that finished and gives one message.
- A refused file (threat found, too large, type not accepted, attachments off) throws `RystemApiException` with `AttachmentIndex`; nothing is sent.
- To upload once and send several times, use `IRystemUploadClient.UploadAsync` and then `EmailAttachment.FromUpload(uploadId)`. Such an upload expires, after 24 hours unless the service says otherwise. `GetUploadAsync` reads it; `DeleteUploadAsync` deletes it and returns false when the service no longer has it.
- A client has at most 2 uploads and 2 sends with files in progress (`UploadConcurrency`, 1 or 2); the others wait for their turn. The service takes 2 uploads at once for one API key, so several processes with one key can be refused; the client then waits about 5, 10 and 20 seconds.
- A file must arrive at 64 KiB a second or more, with no pause longer than 15 seconds. A file refused as too slow may show only as a broken connection, without an error code.
- Requests of one address are limited (30 a minute): a message with many files may wait for `Retry-After`.

## Never send twice

- Every send has an idempotency key: yours, or a random one made for that call. All attempts carry the same key and the same bytes.
- A message is read when `SendAsync` is called: you may reuse its lists and variables as soon as it returns its task. The bytes of `FromBytes` are not copied, and files and streams are read while sending.
- Network failures, timeouts, `408`, `429`, `500`, `502`, `503`, `504` are retried (4 attempts, about 1, 2 and 4 seconds apart, `Retry-After` honoured up to 120 seconds, within 5 minutes). Refusals such as `400`, `403`, `409` or `422` are not. `upload_too_slow` and `storage_capacity_exceeded` are tried only once more.
- When a send fails or is cancelled and `MayHaveBeenAccepted` is true, send the same message again **with `IdempotencyKey`** of the exception: an accepted message is answered again, with `Duplicate` true.
- If your application can restart, choose the key yourself and store it before sending.
- The service forgets a key when it deletes the message, 90 days after it finished. Keys are scoped to the API key: after rotating it, a repeated key makes a new message.
- A status of `Uncertain` means the message may have been delivered. The client never sends it again; a new key may deliver it twice.
- Do not add another layer of retries around the client. A request that another layer sent again is reported with `MayHaveBeenAccepted` true.

## Errors

`RystemApiException` carries the HTTP status, the stable code (`ErrorCode`, and `Code` as written), `RetryAfter`, the idempotency key, `MayHaveBeenAccepted` and, where they apply, `Variable`, `MaximumRecipients`, `Window` and `AttachmentIndex`. A message the client cannot send as it is throws `ArgumentException`, and a source it cannot read throws its own exception, both without a retry. Whatever else a handler of your pipeline throws becomes a `RystemApiException` with that exception inside, the key and the doubt, and is not retried. `MayHaveBeenAccepted` speaks of the call that failed: it is false when a repeated send fails at an upload, although an earlier call with the same key may have been accepted. A cancelled send throws `RystemOperationCanceledException`, an `OperationCanceledException`. Neither text ever contains the API key, addresses, content or file names. Values a newer service adds are reported as `Unknown` with their text, not as errors.

`AcceptedByTransport` means the next mail server took the message, not that it reached anyone. Follow the outcome with `GetStatusAsync`, `GetEventsAsync` or webhooks.

## Webhooks

The verifier checks the signature and the age of a request and returns its event. Give it the body exactly as it arrived.

```csharp
var verifier = new RystemWebhookVerifier([currentSecret]); // add the previous one during a rotation

app.MapPost("/webhooks/rystem", async (HttpRequest request, CancellationToken cancellationToken) =>
{
    // Anyone can post to this address, so stop reading at a limit. The service sends at most 8 KiB.
    var body = new byte[16 * 1024 + 1];
    var length = await request.Body.ReadAtLeastAsync(body, body.Length, throwOnEndOfStream: false, cancellationToken);
    if (length == body.Length) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    if (!verifier.TryVerify(name => request.Headers[name], body.AsMemory(0, length), out var notification))
        return Results.Unauthorized();
    // A delivery can arrive twice and out of order: act once on each notification.Id, order by notification.Sequence.
    await inbox.AddOnceAsync(notification, cancellationToken);
    return Results.NoContent();
});
```

Keep the server's clock synchronized: a request more than 300 seconds off is refused. Keep the limit on what is read, whatever framework receives the request, and answer quickly with a `2xx`.

## Server requirements

Version 0.1 needs a service with the public send, status and events API, `GET /api/email/openapi.json` 1.0; attachments need the upload route and attachments switched on in the installation, templates and hosted unsubscribe links their settings, and webhooks an installation with webhooks on and the request format with `specVersion` `1`. While the version is `0.x` a release may change its surface.

## License

MIT; see `LICENSE.txt`. It covers this client library only, not the service.

More: [the SDK guide](https://github.com/KeyserDSoze/Rystem.CommunicationServices/blob/main/docs/dotnet-sdk.md).
