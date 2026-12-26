using Microsoft.AspNetCore.Mvc;
using Rystem.CommunicationServices.Business.Marketplace;

namespace Rystem.CommunicationServices.Applications.Marketplace;

/// <summary>The one public route of the hub: the static key, then the signature over the exact bytes.</summary>
public static class MarketplaceWebhookEndpoints
{
    public const int MaximumBytes = 256 * 1024;

    public static void MapMarketplaceWebhook(this WebApplication app) =>
        app.MapPost("/api/marketplace/webhook", ReceiveAsync).AllowAnonymous().WithMetadata(new RequestSizeLimitAttribute(MaximumBytes));

    private static async Task<IResult> ReceiveAsync(HttpContext http, MarketplaceWebhookService webhooks,
        WebhookSettings settings, IHostEnvironment environment, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!http.Request.IsHttps && !environment.IsDevelopment()) return Results.BadRequest();
        if (!webhooks.KeyMatches(One(http, settings.KeyHeader))) return Results.Unauthorized();
        if (await ReadAsync(http.Request, ct) is not { } body) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        return await webhooks.ReceiveAsync(new(One(http, "X-Agic-Signature"), One(http, "X-Agic-Event-Id"),
            One(http, "X-Agic-Event-Type"), One(http, "X-Agic-Idempotency-Key")), body, ct) switch
        {
            WebhookOutcome.Accepted => Results.Ok(),
            WebhookOutcome.Invalid => Results.BadRequest(),
            _ => Results.Unauthorized()
        };
    }

    private static string? One(HttpContext http, string name) =>
        http.Request.Headers[name] is { Count: 1 } values ? values[0] : null;

    private static async Task<byte[]?> ReadAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength > MaximumBytes) return null;
        using var body = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(buffer, ct)) > 0)
        {
            if (body.Length + read > MaximumBytes) return null;
            body.Write(buffer, 0, read);
        }
        return body.ToArray();
    }
}
