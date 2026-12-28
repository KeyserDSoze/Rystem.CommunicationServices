using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>Where the organization's mail events are sent (003). A signing secret is returned when it is made and
/// never again. While webhooks are off every route answers feature_disabled.</summary>
public static class WebhookEndpoints
{
    private const int PageSize = 50, MaximumPageSize = 100;

    public static void MapWebhookEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/admin/email/webhooks").RequireAuthorization(AdminEndpoints.ReadyPolicy);
        group.MapGet("", List).AddEndpointFilter(Offered);
        group.MapPost("", Create).AddEndpointFilter(AdminEndpoints.ValidateCsrf).AddEndpointFilter(Offered);
        group.MapPost("/{id:guid}", Update).AddEndpointFilter(AdminEndpoints.ValidateCsrf).AddEndpointFilter(Offered);
        group.MapPost("/{id:guid}/enabled", Enable).AddEndpointFilter(AdminEndpoints.ValidateCsrf).AddEndpointFilter(Offered);
        group.MapPost("/{id:guid}/delete", Delete).AddEndpointFilter(AdminEndpoints.ValidateCsrf).AddEndpointFilter(Offered);
        group.MapPost("/{id:guid}/test", Test).AddEndpointFilter(AdminEndpoints.ValidateCsrf).AddEndpointFilter(Offered);
        group.MapPost("/{id:guid}/rotate-secret", Rotate).AddEndpointFilter(AdminEndpoints.ValidateCsrf).AddEndpointFilter(Offered);
        group.MapGet("/{id:guid}/deliveries", Deliveries).AddEndpointFilter(Offered);
        group.MapPost("/{id:guid}/deliveries/{deliveryId:guid}/redeliver", Redeliver)
            .AddEndpointFilter(AdminEndpoints.ValidateCsrf).AddEndpointFilter(Offered);
        group.MapPost("/{id:guid}/replay", Replay).AddEndpointFilter(AdminEndpoints.ValidateCsrf).AddEndpointFilter(Offered);
    }

    private static async ValueTask<object?> Offered(EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
        WebhookConfiguration.Administers(context.HttpContext.RequestServices.GetRequiredService<IConfiguration>())
            ? await next(context)
            : AdminError.Result(StatusCodes.Status404NotFound, AdminError.FeatureDisabled);

    // Resolved in the handlers: with webhooks off there is no key to build them with.
    private static WebhookEndpointService Service(HttpContext http) =>
        http.RequestServices.GetRequiredService<WebhookEndpointService>();

    private static IWebhookEndpointStore Store(HttpContext http) =>
        http.RequestServices.GetRequiredService<IWebhookEndpointStore>();

    private static async Task<IResult> List(HttpContext http, CancellationToken ct) =>
        Results.Ok(await Store(http).ListAsync(TransportEndpoints.Actor(http), ct));

    private static async Task<IResult> Create(SaveRequest request, HttpContext http, CancellationToken ct)
    {
        if (request.ExpectedVersion is not null) return Invalid();
        var created = await Service(http).CreateAsync(TransportEndpoints.Actor(http),
            new(request.Url, request.Types, request.IncludeRecipient ?? false), ct);
        return created.Outcome == WebhookOutcome.Done
            ? Results.Json(new { id = created.Id, secret = created.Secret }, statusCode: StatusCodes.Status201Created)
            : Failure(http, created.Outcome);
    }

    private static async Task<IResult> Update(Guid id, SaveRequest request, HttpContext http, CancellationToken ct)
    {
        // The opt-in is said again with every change, so that none turns it off unseen.
        if (request.ExpectedVersion is not { } version || request.IncludeRecipient is not { } recipient) return Invalid();
        return Done(http, await Service(http).UpdateAsync(TransportEndpoints.Actor(http), id,
            new(request.Url, request.Types, recipient), version, ct));
    }

    private static async Task<IResult> Enable(Guid id, EnableRequest request, HttpContext http, CancellationToken ct) =>
        request.Enabled is not { } enabled || request.ExpectedVersion is not { } version
            ? Invalid()
            : Done(http, await Service(http).SetEnabledAsync(TransportEndpoints.Actor(http), id, enabled, version, ct));

    private static async Task<IResult> Delete(Guid id, DeleteRequest request, HttpContext http, CancellationToken ct) =>
        request.ExpectedVersion is not { } version
            ? Invalid()
            : Done(http, await Service(http).DeleteAsync(TransportEndpoints.Actor(http), id, version, ct));

    private static async Task<IResult> Test(Guid id, HttpContext http, CancellationToken ct)
    {
        var outcome = await Service(http).TestAsync(TransportEndpoints.Actor(http), id, ct);
        return outcome == WebhookOutcome.Done ? Results.Accepted() : Failure(http, outcome);
    }

    private static async Task<IResult> Rotate(Guid id, RotateRequest request, HttpContext http, CancellationToken ct)
    {
        if (request.ExpectedVersion is not { } version) return Invalid();
        var rotated = await Service(http).RotateAsync(TransportEndpoints.Actor(http), id,
            request.OverlapHours ?? WebhookEndpointService.DefaultOverlapHours, version, ct);
        return rotated.Outcome == WebhookOutcome.Done
            ? Results.Ok(new { secret = rotated.Secret })
            : Failure(http, rotated.Outcome);
    }

    private static async Task<IResult> Deliveries(Guid id, string? state, Guid? before, int? limit, HttpContext http,
        CancellationToken ct)
    {
        var size = limit ?? PageSize;
        if (size is < 1 or > MaximumPageSize ||
            state is not (null or "pending" or "in_progress" or "succeeded" or "failed" or "cancelled"))
            return Invalid();
        var actor = TransportEndpoints.Actor(http);
        var store = Store(http);
        if (!(await store.ListAsync(actor, ct)).Any(x => x.Id == id)) return Failure(http, WebhookOutcome.NotFound);
        // One more than asked tells whether there is another page.
        var found = await store.DeliveriesAsync(actor, id, state, before, size + 1, ct);
        return Results.Ok(new
        {
            items = found.Take(size).Select(x => new
            {
                x.Id, eventId = MailEvent.Identifier(x.EventId), x.Type, x.State, x.Attempts, x.Replayed, x.CreatedAt,
                x.NextAttemptAt, x.CompletedAt, x.History
            }),
            next = found.Count > size ? (Guid?)found[size - 1].Id : null
        });
    }

    private static async Task<IResult> Redeliver(Guid id, Guid deliveryId, HttpContext http, CancellationToken ct)
    {
        var outcome = await Service(http).RedeliverAsync(TransportEndpoints.Actor(http), id, deliveryId, ct);
        return outcome switch
        {
            WebhookOutcome.Done => Results.Accepted(),
            WebhookOutcome.Busy => AdminError.Result(StatusCodes.Status409Conflict, AdminError.WebhookDeliveryPending),
            _ => Failure(http, outcome)
        };
    }

    private static async Task<IResult> Replay(Guid id, ReplayRequest request, HttpContext http, CancellationToken ct)
    {
        if (request.From is not { } from || request.To is not { } to) return Invalid();
        var (outcome, queued) = await Service(http).ReplayAsync(TransportEndpoints.Actor(http), id, from, to, request.Types, ct);
        return outcome switch
        {
            WebhookOutcome.Done => Results.Accepted(value: new { queued }),
            WebhookOutcome.Busy => AdminError.Result(StatusCodes.Status409Conflict, AdminError.ReplayRunning),
            _ => Failure(http, outcome)
        };
    }

    private static IResult Done(HttpContext http, WebhookOutcome outcome) =>
        outcome == WebhookOutcome.Done ? Results.NoContent() : Failure(http, outcome);

    private static IResult Invalid() => AdminError.Result(StatusCodes.Status400BadRequest, AdminError.InvalidRequest);

    private static IResult Failure(HttpContext http, WebhookOutcome outcome) => outcome switch
    {
        WebhookOutcome.Forbidden => Results.Forbid(),
        WebhookOutcome.NotFound => AdminError.Result(StatusCodes.Status404NotFound, AdminError.NotFound),
        WebhookOutcome.Conflict => AdminError.Result(StatusCodes.Status409Conflict, AdminError.VersionConflict),
        WebhookOutcome.Limit => AdminError.Result(StatusCodes.Status409Conflict, AdminError.LimitReached),
        WebhookOutcome.TooMany => AdminError.TooManyRequests(http),
        WebhookOutcome.Inactive => AdminError.Result(StatusCodes.Status409Conflict, AdminError.WebhookInactive),
        WebhookOutcome.TooLarge => AdminError.Result(StatusCodes.Status400BadRequest, AdminError.ReplayTooLarge),
        WebhookOutcome.ReplayQuota => AdminError.Result(StatusCodes.Status429TooManyRequests, AdminError.ReplayQuotaExceeded),
        WebhookOutcome.UrlNotAllowed => AdminError.Result(StatusCodes.Status400BadRequest, AdminError.WebhookUrlNotAllowed),
        _ => Invalid()
    };

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record SaveRequest(string? Url, string[]? Types, bool? IncludeRecipient, long? ExpectedVersion)
    {
        public override string ToString() => "SaveRequest [redacted]";
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record EnableRequest(bool? Enabled, long? ExpectedVersion);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record DeleteRequest(long? ExpectedVersion);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record RotateRequest(int? OverlapHours, long? ExpectedVersion);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record ReplayRequest(DateTimeOffset? From, DateTimeOffset? To, string[]? Types);
}
