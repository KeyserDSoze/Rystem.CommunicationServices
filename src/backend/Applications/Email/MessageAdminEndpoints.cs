using System.Globalization;
using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>The organization's messages and the test send (002-FR-045, 002-FR-046). Never a body.</summary>
public static class MessageAdminEndpoints
{
    private const int DefaultPage = 25, MaximumPage = 100;

    public static void MapMessageAdminEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/admin/email/messages").RequireAuthorization(AdminEndpoints.ReadyPolicy);
        group.MapGet("", List);
        group.MapGet("/{id:guid}", Read);
        group.MapPost("/test", SendTest).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
    }

    private static async Task<IResult> List(HttpContext http, IMessageQueryStore store, int? limit, Guid? after, string? state,
        Guid? sender, string? from, string? to, Guid? serviceId, CancellationToken ct)
    {
        if (limit is < 1 or > MaximumPage || after == Guid.Empty || sender == Guid.Empty ||
            state is not null && !MessageStates.All.Contains(state, StringComparer.Ordinal) ||
            !TryInstant(from, out var since) || !TryInstant(to, out var until))
            return AdminError.Result(StatusCodes.Status400BadRequest, AdminError.InvalidRequest);
        return Results.Ok(await store.ListAsync(TransportEndpoints.Actor(http),
            new(state, sender, since, until, after, limit ?? DefaultPage, serviceId), ct));
    }

    private static async Task<IResult> Read(Guid id, HttpContext http, IMessageQueryStore store, IMailEventReader events,
        CancellationToken ct)
    {
        var actor = TransportEndpoints.Actor(http);
        if (await store.ReadAsync(actor, id, ct) is not { } message)
            return AdminError.Result(StatusCodes.Status404NotFound, AdminError.NotFound);
        return Results.Ok(message with
        {
            Events = (await events.ReadAsync(actor, id, ct)).Select(item => new MessageEvent(item.Sequence,
                MailEventTypes.Name(item.Type), item.OccurredAt, item.RecipientIndex,
                item.Transport is { } transport ? TransportKinds.Name(transport) : null, item.Attempt, item.SmtpCode,
                item.EnhancedStatus, item.Reason)).ToArray()
        });
    }

    private static async Task<IResult> SendTest(TestRequest request, HttpContext http, PortalTestSendService service,
        CancellationToken ct)
    {
        if (request.SenderId is not { } sender || sender == Guid.Empty)
            return AdminError.Result(StatusCodes.Status400BadRequest, AdminError.InvalidRequest);
        var result = await service.SendAsync(TransportEndpoints.Actor(http), sender, request.Recipient, ct);
        static IResult Conflict(string code) => AdminError.Result(StatusCodes.Status409Conflict, code);
        switch (result.Status)
        {
            case TestSendStatus.Enqueued:
                return Results.Accepted($"/api/admin/email/messages/{result.MessageId}", new { id = result.MessageId });
            case TestSendStatus.Forbidden: return Results.Forbid();
            case TestSendStatus.RecipientInvalid:
                return AdminError.Result(StatusCodes.Status400BadRequest, AdminError.RecipientInvalid);
            case TestSendStatus.SenderNotReady: return Conflict(AdminError.SenderNotReady);
            case TestSendStatus.SenderDomainNotReady: return Conflict(AdminError.SenderDomainNotReady);
            case TestSendStatus.TransportNotConfigured: return Conflict(AdminError.TransportNotConfigured);
            case TestSendStatus.RecipientSuppressed: return Conflict(AdminError.RecipientSuppressed);
            case TestSendStatus.ContentRejected:
                return AdminError.Result(StatusCodes.Status422UnprocessableEntity, AdminError.ContentRejected);
            case TestSendStatus.ContentUnchecked: return AdminError.ContentUnchecked(http);
            case TestSendStatus.SendingOnHold: return Conflict(AdminError.SendingOnHold);
            case TestSendStatus.SubscriptionInactive: return Conflict(AdminError.SubscriptionInactive);
            case TestSendStatus.ServiceArchived: return Conflict(AdminError.ServiceArchived);
            case TestSendStatus.SendingRefused: return AdminError.SendingRefused(http, result.Refusal!);
            case TestSendStatus.LimitReached:
                http.Response.Headers.RetryAfter = Math.Ceiling(result.RetryAfter!.Value.TotalSeconds)
                    .ToString(CultureInfo.InvariantCulture);
                return AdminError.Result(StatusCodes.Status429TooManyRequests, AdminError.TestLimitReached);
            case TestSendStatus.Throttled: return AdminError.TooManyRequests(http);
            default: return Conflict(AdminError.LimitReached);
        }
    }

    // UTC instants only, so that a filter means the same everywhere.
    private static bool TryInstant(string? value, out DateTimeOffset? instant)
    {
        instant = null;
        if (value is null) return true;
        if (!DateTimeOffset.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var parsed)) return false;
        instant = parsed;
        return true;
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record TestRequest(Guid? SenderId, string? Recipient)
    {
        public override string ToString() => "TestRequest [redacted]";
    }
}
