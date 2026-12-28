using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Rystem.CommunicationServices.Client.Tests;

/// <summary>Where the sample of the package README keeps what it receives.</summary>
internal interface IInbox
{
    Task AddOnceAsync(EmailEvent notification, CancellationToken cancellationToken);
}

/// <summary>The webhook sample of the package README, compiled and run: a test keeps the two the same.</summary>
internal static class WebhookSample
{
    public static void Map(WebApplication app, string currentSecret, IInbox inbox)
    {
        // sample-begin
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
        // sample-end
    }
}
