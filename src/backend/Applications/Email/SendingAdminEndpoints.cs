using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Business.Email;

namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>An organization's sending limits and pause, and the operator's management of every one (015).</summary>
public static class SendingAdminEndpoints
{
    public const string Platform = "/api/admin/platform/sending";

    public static void MapSendingAdminEndpoints(this WebApplication app)
    {
        app.MapGet("/api/admin/email/sending", Mine).RequireAuthorization(AdminEndpoints.ReadyPolicy);
        var platform = app.MapGroup("/api/admin/platform/sending").RequireAuthorization(AdminEndpoints.PlatformPolicy);
        platform.MapGet("", Overview);
        platform.MapPost("/settings", SaveSettings).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        platform.MapPost("/organizations/{id:guid}/limits", SaveLimits).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        platform.MapPost("/organizations/{id:guid}/pause", Pause).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        platform.MapPost("/organizations/{id:guid}/release", Release).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
    }

    private static async Task<IResult> Mine(HttpContext http, ISendingAdministrationStore store, CancellationToken ct) =>
        Json(await store.ViewAsync(TransportEndpoints.Actor(http), ct));

    private static async Task<IResult> Overview(HttpContext http, ISendingAdministrationStore store, CancellationToken ct) =>
        Json(await store.OverviewAsync(TransportEndpoints.Actor(http), ct));

    private static IResult Json(string? json) =>
        json is null ? Results.Forbid() : Results.Text(json, "application/json");

    private static async Task<IResult> SaveSettings(SettingsRequest request, HttpContext http,
        ISendingAdministrationStore store, CancellationToken ct) => request.Version is { } version
        ? Result(await store.SaveSettingsAsync(TransportEndpoints.Actor(http), version, new(request.StartingPerHour,
            request.StartingPerDay, request.StandardPerHour, request.StandardPerDay, request.PerMessage, request.AutoPause,
            request.WindowHours, request.MinimumSample, request.MinimumHard, request.HardPercent,
            request.ComplaintWindowHours, request.MinimumComplaints, request.ComplaintPerMille), ct))
        : Result(SendingChangeStatus.Invalid);

    private static async Task<IResult> SaveLimits(Guid id, LimitsRequest request, HttpContext http,
        SendingAdministrationService service, CancellationToken ct) => request.Version is { } version
        ? Result(await service.SaveLimitsAsync(TransportEndpoints.Actor(http), id, version, request.Level,
            request.PerHour, request.PerDay, ct))
        : Result(SendingChangeStatus.Invalid);

    private static async Task<IResult> Pause(Guid id, ReasonRequest request, HttpContext http,
        SendingAdministrationService service, CancellationToken ct) => request.Version is { } version
        ? Result(await service.PauseAsync(TransportEndpoints.Actor(http), id, version, request.Reason, ct))
        : Result(SendingChangeStatus.Invalid);

    private static async Task<IResult> Release(Guid id, ReasonRequest request, HttpContext http,
        SendingAdministrationService service, CancellationToken ct) => request.Version is { } version
        ? Result(await service.ReleaseAsync(TransportEndpoints.Actor(http), id, version, request.Reason, ct))
        : Result(SendingChangeStatus.Invalid);

    private static IResult Result(SendingChangeStatus status) => status switch
    {
        SendingChangeStatus.Done => Results.NoContent(),
        SendingChangeStatus.Forbidden => Results.Forbid(),
        SendingChangeStatus.NotFound => AdminError.Result(StatusCodes.Status404NotFound, AdminError.NotFound),
        SendingChangeStatus.Invalid => AdminError.Result(StatusCodes.Status400BadRequest, AdminError.InvalidRequest),
        SendingChangeStatus.VersionConflict => AdminError.Result(StatusCodes.Status409Conflict, AdminError.VersionConflict),
        _ => AdminError.Result(StatusCodes.Status409Conflict, AdminError.Conflict)
    };

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record SettingsRequest(int? StartingPerHour, int? StartingPerDay, int? StandardPerHour,
        int? StandardPerDay, int? PerMessage, bool? AutoPause, int? WindowHours, int? MinimumSample, int? MinimumHard,
        int? HardPercent, int? ComplaintWindowHours, int? MinimumComplaints, int? ComplaintPerMille, long? Version);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record LimitsRequest(string? Level, int? PerHour, int? PerDay, long? Version);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record ReasonRequest(string? Reason, long? Version);
}
