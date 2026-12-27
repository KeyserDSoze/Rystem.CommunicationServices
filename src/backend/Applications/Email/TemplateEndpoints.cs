using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Templates;
using Rystem.CommunicationServices.Domains.Templates;

namespace Rystem.CommunicationServices.Applications.Email;

public static class TemplateEndpoints
{
    /// <summary>Source of every part at its limit, after JSON escaping.</summary>
    public const int MaximumDraftBytes = 256 * 1024;

    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static void MapTemplateEndpoints(this WebApplication app)
    {
        var templates = app.MapGroup("/api/admin/email/templates").RequireAuthorization(AdminEndpoints.ReadyPolicy);
        templates.MapGet("", List);
        templates.MapPost("", Create).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        templates.MapGet("/{id:guid}", Get);
        templates.MapGet("/{id:guid}/versions/{number:int}", GetVersion);
        templates.MapPost("/{id:guid}/draft", CreateDraft).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        templates.MapPost("/{id:guid}/draft/save", SaveDraft).AddEndpointFilter(AdminEndpoints.ValidateCsrf)
            .WithMetadata(new RequestSizeLimitAttribute(MaximumDraftBytes));
        templates.MapPost("/{id:guid}/draft/delete", DeleteDraft).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        templates.MapPost("/{id:guid}/draft/publish", Publish).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        templates.MapPost("/{id:guid}/versions/{number:int}/activate", Activate).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        templates.MapPost("/{id:guid}/versions/{number:int}/retire", Retire).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        templates.MapPost("/{id:guid}/usage", SetUsage).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        templates.MapPost("/{id:guid}/archive", Archive).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        templates.MapPost("/{id:guid}/preview", Preview).AddEndpointFilter(AdminEndpoints.ValidateCsrf)
            .WithMetadata(new RequestSizeLimitAttribute(MaximumDraftBytes));
        templates.MapPost("/{id:guid}/test-send", SendTest).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
    }

    private static MembershipActor Actor(HttpContext http) => new(Guid.Parse(http.User.FindFirstValue(AdminAuthentication.TenantClaim)!),
        Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!),
        long.Parse(http.User.FindFirstValue(AdminAuthentication.VersionClaim)!, CultureInfo.InvariantCulture));

    private static async Task<IResult> List(Guid? after, int? limit, Guid? serviceId, HttpContext http, TemplateService templates,
        CancellationToken ct)
    {
        var result = await templates.ListAsync(Actor(http), after, limit ?? 50, ct, serviceId);
        return result.Status == DomainStatus.Success
            ? Results.Ok(result.Templates!.Select(Summary)) : Refused(result.Status);
    }

    private static async Task<IResult> Create(CreateTemplateRequest request, HttpContext http, TemplateService templates,
        CancellationToken ct) =>
        Detail(await templates.CreateAsync(Actor(http), request.Name, ct, request.ServiceId), StatusCodes.Status201Created);

    private static async Task<IResult> Get(Guid id, HttpContext http, TemplateService templates, CancellationToken ct) =>
        Detail(await templates.GetAsync(Actor(http), id, ct), StatusCodes.Status200OK);

    private static async Task<IResult> GetVersion(Guid id, int number, HttpContext http, TemplateService templates,
        CancellationToken ct) => Version(await templates.GetVersionAsync(Actor(http), id, number, ct));

    private static async Task<IResult> CreateDraft(Guid id, CreateDraftRequest request, HttpContext http, TemplateService templates,
        CancellationToken ct) =>
        request.ExpectedRevision is not long revision ? Results.BadRequest()
            : Detail(await templates.CreateDraftAsync(Actor(http), id, revision, request.FromVersion, ct),
                StatusCodes.Status201Created);

    private static async Task<IResult> SaveDraft(Guid id, SaveDraftRequest request, HttpContext http, TemplateService templates,
        CancellationToken ct)
    {
        if (request.ExpectedRevision is not long revision || request.Subject is null) return Results.BadRequest();
        string? sample = null;
        if (request.SampleVariables.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            if (TemplateVariablesJson.Read(request.SampleVariables) is null)
                return AdminError.Result(StatusCodes.Status400BadRequest, AdminError.InvalidTemplateVariables);
            sample = JsonSerializer.Serialize(request.SampleVariables, Compact);
        }
        return Version(await templates.SaveDraftAsync(Actor(http), id, revision,
            new(request.Subject, request.HtmlBody, request.TextBody), sample, ct));
    }

    private static async Task<IResult> DeleteDraft(Guid id, RevisionRequest request, HttpContext http, TemplateService templates,
        CancellationToken ct) =>
        request.ExpectedRevision is not long revision ? Results.BadRequest()
            : Detail(await templates.DeleteDraftAsync(Actor(http), id, revision, ct), StatusCodes.Status200OK);

    private static async Task<IResult> Publish(Guid id, RevisionRequest request, HttpContext http, TemplateService templates,
        CancellationToken ct) =>
        request.ExpectedRevision is not long revision ? Results.BadRequest()
            : Detail(await templates.PublishAsync(Actor(http), id, revision, ct), StatusCodes.Status200OK);

    private static async Task<IResult> Activate(Guid id, int number, RevisionRequest request, HttpContext http,
        TemplateService templates, CancellationToken ct) =>
        request.ExpectedRevision is not long revision ? Results.BadRequest()
            : Detail(await templates.ActivateAsync(Actor(http), id, revision, number, ct), StatusCodes.Status200OK);

    private static async Task<IResult> Retire(Guid id, int number, RevisionRequest request, HttpContext http,
        TemplateService templates, CancellationToken ct) =>
        request.ExpectedRevision is not long revision ? Results.BadRequest()
            : Detail(await templates.RetireAsync(Actor(http), id, revision, number, ct), StatusCodes.Status200OK);

    private static async Task<IResult> SetUsage(Guid id, UsageRequest request, HttpContext http, TemplateService templates,
        CancellationToken ct) =>
        request is not { ExpectedRevision: long revision, AllSenders: bool allSenders, SenderIds: { } senders,
            AllKeys: bool allKeys, KeyIds: { } keys }
            ? Results.BadRequest()
            : Detail(await templates.SetUsageAsync(Actor(http), id, revision, new(allSenders, senders, allKeys, keys), ct),
                StatusCodes.Status200OK);

    private static async Task<IResult> Archive(Guid id, RevisionRequest request, HttpContext http, TemplateService templates,
        CancellationToken ct) =>
        request.ExpectedRevision is not long revision ? Results.BadRequest()
            : Detail(await templates.ArchiveAsync(Actor(http), id, revision, ct), StatusCodes.Status200OK);

    private static async Task<IResult> Preview(Guid id, PreviewRequest request, HttpContext http, TemplateService templates,
        CancellationToken ct)
    {
        if (request.Version is not (int number and >= 1)) return Results.BadRequest();
        if (Variables(request.Variables) is not { } variables)
            return AdminError.Result(StatusCodes.Status400BadRequest, AdminError.InvalidTemplateVariables);
        var preview = await templates.PreviewAsync(Actor(http), id, number, variables, ct);
        if (preview.Status != DomainStatus.Success) return Refused(preview.Status, error: preview.Error);
        var rendered = preview.Rendering!;
        return rendered.Status != TemplateRenderingStatus.Rendered ? Unrenderable(rendered)
            : Results.Ok(new PreviewDto(number, State(preview.Version!.Version.State), rendered.Subject!, rendered.Html,
                rendered.Text, preview.TextGenerated, preview.Warnings!));
    }

    private static async Task<IResult> SendTest(Guid id, TestSendRequest request, HttpContext http,
        TemplateTestSendService tests, CancellationToken ct)
    {
        if (request is not { Version: int number and >= 1, SenderId: { } sender, RequestId: { } requestId }
            || sender == Guid.Empty || requestId == Guid.Empty)
            return Results.BadRequest();
        if (Variables(request.Variables) is not { } variables)
            return AdminError.Result(StatusCodes.Status400BadRequest, AdminError.InvalidTemplateVariables);
        var result = await tests.SendAsync(Actor(http), id, number, sender, request.Recipient, variables, requestId, ct);
        static IResult Conflict(string code) => AdminError.Result(StatusCodes.Status409Conflict, code);
        switch (result.Status)
        {
            case TemplateTestStatus.Enqueued:
                return Results.Accepted($"/api/admin/email/messages/{result.MessageId}", new { messageId = result.MessageId });
            case TemplateTestStatus.Forbidden: return Results.Forbid();
            case TemplateTestStatus.NotFound: return Results.NotFound();
            case TemplateTestStatus.InvalidTemplate: return Refused(DomainStatus.Invalid, error: result.Error);
            case TemplateTestStatus.Unrenderable: return Unrenderable(result.Rendering!);
            case TemplateTestStatus.RecipientInvalid:
                return AdminError.Result(StatusCodes.Status400BadRequest, AdminError.RecipientInvalid);
            case TemplateTestStatus.SenderNotReady: return Conflict(AdminError.SenderNotReady);
            case TemplateTestStatus.SenderDomainNotReady: return Conflict(AdminError.SenderDomainNotReady);
            case TemplateTestStatus.SenderNotAllowed: return Conflict(AdminError.TemplateSenderNotAllowed);
            case TemplateTestStatus.TemplateUnavailable: return Conflict(AdminError.TemplateUnavailable);
            case TemplateTestStatus.VersionConflict: return Conflict(AdminError.VersionConflict);
            case TemplateTestStatus.RequestReused: return Conflict(AdminError.IdempotencyConflict);
            case TemplateTestStatus.TransportNotConfigured: return Conflict(AdminError.TransportNotConfigured);
            case TemplateTestStatus.RecipientSuppressed: return Conflict(AdminError.RecipientSuppressed);
            case TemplateTestStatus.ContentRejected:
                return AdminError.Result(StatusCodes.Status422UnprocessableEntity, AdminError.ContentRejected);
            case TemplateTestStatus.ContentUnchecked: return AdminError.ContentUnchecked(http);
            case TemplateTestStatus.SendingOnHold: return Conflict(AdminError.SendingOnHold);
            case TemplateTestStatus.SubscriptionInactive: return Conflict(AdminError.SubscriptionInactive);
            case TemplateTestStatus.ServiceArchived: return Conflict(AdminError.ServiceArchived);
            case TemplateTestStatus.SendingRefused: return AdminError.SendingRefused(http, result.Refusal!);
            case TemplateTestStatus.LimitReached:
                http.Response.Headers.RetryAfter = Math.Ceiling(result.RetryAfter!.Value.TotalSeconds)
                    .ToString(CultureInfo.InvariantCulture);
                return AdminError.Result(StatusCodes.Status429TooManyRequests, AdminError.TestLimitReached);
            case TemplateTestStatus.Throttled: return AdminError.TooManyRequests(http);
            case TemplateTestStatus.CapacityExceeded: return Conflict(AdminError.LimitReached);
            default: return Results.BadRequest();
        }
    }

    private static TemplateVariables? Variables(JsonElement value) =>
        value.ValueKind == JsonValueKind.Undefined ? TemplateVariables.Empty : TemplateVariablesJson.Read(value);

    /// <summary>The codes of the public send API, naming the variable where there is one, never its value.</summary>
    private static IResult Unrenderable(TemplateRendering rendering)
    {
        var code = rendering.Status switch
        {
            TemplateRenderingStatus.MissingVariable => AdminError.MissingTemplateVariable,
            TemplateRenderingStatus.InvalidVariable => AdminError.InvalidTemplateVariable,
            TemplateRenderingStatus.TooLarge => AdminError.TemplateRenderedTooLarge,
            TemplateRenderingStatus.Empty => AdminError.TemplateRenderedEmpty,
            _ => AdminError.InvalidRenderedSubject
        };
        return rendering.Variable is null ? AdminError.Result(StatusCodes.Status400BadRequest, code)
            : Results.Json(new { code, variable = rendering.Variable }, statusCode: StatusCodes.Status400BadRequest);
    }

    private static TemplateDto Summary(TemplateSummary x) =>
        new(x.Id, x.Name, x.CurrentVersion, x.DraftVersion, x.Archived, x.Revision, x.ServiceId);

    private static IResult Detail(TemplateResult result, int success)
    {
        if (result.Status != DomainStatus.Success) return Refused(result.Status, result.Reason, result.Error);
        var template = result.Template!;
        var x = template.Summary;
        return Results.Json(new TemplateDetailDto(x.Id, x.Name, x.CurrentVersion, x.DraftVersion, x.Archived, x.Revision,
            template.Usage, template.Versions.Select(v => new VersionSummaryDto(v.Number, State(v.State), v.Revision, v.PublishedAt))
                .ToArray(), result.Warnings, x.ServiceId), statusCode: success);
    }

    private static IResult Version(TemplateVersionView view)
    {
        if (view.Status != DomainStatus.Success) return Refused(view.Status, view.Reason, view.Error);
        var version = view.Version!.Version;
        var content = view.Version.Content;
        using var sample = view.Version.SampleVariables is { } stored ? JsonDocument.Parse(stored) : null;
        return Results.Json(new VersionDto(version.Number, State(version.State), version.Revision, version.PublishedAt,
            content?.Subject, content?.Html, content?.Text, content?.TextGenerated ?? false, sample?.RootElement.Clone(),
            view.Variables!, view.Warnings!, view.Lists, view.Flags));
    }

    private static string State(TemplateVersionState state) => state switch
    {
        TemplateVersionState.Draft => "draft",
        TemplateVersionState.Published => "published",
        _ => "retired"
    };

    private static IResult Refused(DomainStatus status, DomainReason reason = DomainReason.None,
        TemplateCompileError? error = null) => status switch
    {
        DomainStatus.Invalid when error is not null => Results.Json(
            new InvalidTemplateDto(AdminError.InvalidTemplate, error.Part, error.Line, error.Column, error.Reason),
            statusCode: StatusCodes.Status400BadRequest),
        DomainStatus.Conflict => AdminError.Result(StatusCodes.Status409Conflict, reason switch
        {
            DomainReason.LimitReached => AdminError.LimitReached,
            DomainReason.AlreadyExists => AdminError.AlreadyExists,
            DomainReason.VersionConflict => AdminError.VersionConflict,
            DomainReason.ServiceArchived => AdminError.ServiceArchived,
            _ => AdminError.Conflict
        }),
        DomainStatus.Forbidden => Results.Forbid(),
        DomainStatus.NotFound => Results.NotFound(),
        _ => Results.BadRequest()
    };

    public sealed record CreateTemplateRequest(string? Name, Guid? ServiceId = null);
    public sealed record CreateDraftRequest(long? ExpectedRevision, int? FromVersion);
    public sealed record SaveDraftRequest(long? ExpectedRevision, string? Subject, string? HtmlBody, string? TextBody,
        JsonElement SampleVariables)
    {
        public override string ToString() => "SaveDraftRequest [redacted]";
    }
    public sealed record RevisionRequest(long? ExpectedRevision);
    public sealed record UsageRequest(long? ExpectedRevision, bool? AllSenders, Guid[]? SenderIds, bool? AllKeys, Guid[]? KeyIds);
    public sealed record PreviewRequest(int? Version, JsonElement Variables)
    {
        public override string ToString() => "PreviewRequest [redacted]";
    }
    public sealed record TestSendRequest(int? Version, Guid? SenderId, string? Recipient, JsonElement Variables,
        Guid? RequestId)
    {
        public override string ToString() => "TestSendRequest [redacted]";
    }
    public sealed record PreviewDto(int Number, string State, string Subject, string? HtmlBody, string? TextBody,
        bool TextGenerated, IReadOnlyList<string> Warnings)
    {
        public override string ToString() => "PreviewDto [redacted]";
    }
    public sealed record TemplateDto(Guid Id, string Name, int? CurrentVersion, int? DraftVersion, bool Archived, long Revision,
        Guid ServiceId);
    public sealed record TemplateDetailDto(Guid Id, string Name, int? CurrentVersion, int? DraftVersion, bool Archived,
        long Revision, TemplateUsage Usage, IReadOnlyList<VersionSummaryDto> Versions, IReadOnlyList<string>? Warnings,
        Guid ServiceId);
    public sealed record VersionSummaryDto(int Number, string State, long Revision, DateTimeOffset? PublishedAt);
    public sealed record VersionDto(int Number, string State, long Revision, DateTimeOffset? PublishedAt, string? Subject,
        string? HtmlBody, string? TextBody, bool TextGenerated, JsonElement? SampleVariables,
        IReadOnlyList<string> Variables, IReadOnlyList<string> Warnings, IReadOnlyList<string> Lists,
        IReadOnlyList<string> Flags)
    {
        public override string ToString() => "VersionDto [redacted]";
    }
    public sealed record InvalidTemplateDto(string Code, string Part, int Line, int Column, string Reason);
}
