using Microsoft.AspNetCore.Http.Features;
using Rystem.CommunicationServices.Business.Mail;

namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>The hosted unsubscribe link (002-FR-044, RFC 8058). Anonymous: the token is the only credential, no cookie
/// is read or set, and the answers never say whether a token was known. A GET changes nothing, because mail scanners
/// follow links.</summary>
public static class UnsubscribeEndpoints
{
    public const int MaximumConcurrentRequests = 16;
    public const int MaximumRequestBytes = 4096;
    private const string Field = "List-Unsubscribe", Value = "One-Click";

    private static readonly byte[] Confirmation = Page("""
        <h1>Unsubscribe / Annulla l'iscrizione</h1>
        <p>Stop receiving these messages from this sender?<br>Vuoi smettere di ricevere questi messaggi da questo mittente?</p>
        <form method="post"><input type="hidden" name="List-Unsubscribe" value="One-Click">
        <button type="submit">Unsubscribe / Annulla l'iscrizione</button></form>
        """);

    private static readonly byte[] Done = Page("""
        <h1>Done / Fatto</h1>
        <p>You will not receive these messages any more.<br>Non riceverai più questi messaggi.</p>
        """);

    public static void MapUnsubscribeEndpoints(this WebApplication app)
    {
        // Its own bound, so that neither these requests nor sending can starve the other.
        var slots = new SemaphoreSlim(MaximumConcurrentRequests, MaximumConcurrentRequests);
        app.MapGet(UnsubscribeService.Route + "{token}", (HttpContext http) =>
            http.Request.IsHttps ? Html(http, Confirmation) : Results.BadRequest()).AllowAnonymous();
        app.MapPost(UnsubscribeService.Route + "{token}", async (string token, HttpContext http, UnsubscribeService service,
            CancellationToken ct) =>
        {
            if (!http.Request.IsHttps) return Results.BadRequest();
            if (http.Request.ContentLength > MaximumRequestBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            if (!http.Request.HasFormContentType) return Results.BadRequest();
            // Also bounds a body that declares no length.
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
                size.MaxRequestBodySize = MaximumRequestBytes;
            if (!slots.Wait(0)) return Unavailable(http);
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(PublicEmailRequestBudget.MaximumDuration);
                IFormCollection form;
                try { form = await http.Request.ReadFormAsync(deadline.Token); }
                catch (BadHttpRequestException e) { return Results.StatusCode(e.StatusCode); }
                catch (InvalidDataException) { return Results.BadRequest(); }
                if (form[Field] != Value) return Results.BadRequest();
                await service.ConfirmAsync(token, deadline.Token);
                return Html(http, Done);
            }
            catch (Exception) when (!ct.IsCancellationRequested) { return Unavailable(http); }
            finally { slots.Release(); }
        }).AllowAnonymous().DisableAntiforgery();
    }

    private static IResult Html(HttpContext http, byte[] page)
    {
        var headers = http.Response.Headers;
        headers.CacheControl = "no-store";
        // The address of this page is the credential.
        headers["Referrer-Policy"] = "no-referrer";
        headers.ContentSecurityPolicy =
            "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";
        headers["X-Robots-Tag"] = "noindex";
        return Results.Bytes(page, "text/html; charset=utf-8");
    }

    private static IResult Unavailable(HttpContext http)
    {
        http.Response.Headers.RetryAfter = "1";
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    private static byte[] Page(string body) => System.Text.Encoding.UTF8.GetBytes(
        "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width\">"
        + "<title>Unsubscribe</title><style>body{font:16px sans-serif;max-width:30em;margin:3em auto;padding:0 1em}"
        + "button{font:inherit;padding:.6em 1em}</style></head><body>" + body + "</body></html>");
}
