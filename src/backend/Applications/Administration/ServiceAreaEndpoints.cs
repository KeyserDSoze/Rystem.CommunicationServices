using System.Globalization;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Business.Administration;

namespace Rystem.CommunicationServices.Applications.Administration;

/// <summary>The services of the signed-in organization (014).</summary>
public static class ServiceAreaEndpoints
{
    public static void MapServiceAreaEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/admin/organizations/current/services").RequireAuthorization(AdminEndpoints.ReadyPolicy);
        group.MapGet("", List);
        group.MapPost("", Create).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/{id:guid}/rename", Rename).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/{id:guid}/archive", Archive).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/{id:guid}/restore", Restore).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
    }

    private static MembershipActor Actor(HttpContext http) => new(
        Guid.Parse(http.User.FindFirstValue(AdminAuthentication.TenantClaim)!),
        Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!),
        long.Parse(http.User.FindFirstValue(AdminAuthentication.VersionClaim)!, CultureInfo.InvariantCulture));

    private static async Task<IResult> List(HttpContext http, ServiceAreaService services, CancellationToken ct) =>
        Results.Ok(await services.ListAsync(Actor(http).TenantId, ct));

    private static async Task<IResult> Create(CreateServiceRequest request, HttpContext http, ServiceAreaService services,
        CancellationToken ct) => Answer(await services.CreateAsync(Actor(http), request.Name, ct), StatusCodes.Status201Created);

    private static async Task<IResult> Rename(Guid id, RenameServiceRequest request, HttpContext http,
        ServiceAreaService services, CancellationToken ct) =>
        Answer(await services.RenameAsync(Actor(http), id, request.Name, request.Version, ct), StatusCodes.Status200OK);

    private static async Task<IResult> Archive(Guid id, ServiceVersionRequest request, HttpContext http,
        ServiceAreaService services, CancellationToken ct) =>
        Answer(await services.SetArchivedAsync(Actor(http), id, true, request.Version, ct), StatusCodes.Status200OK);

    private static async Task<IResult> Restore(Guid id, ServiceVersionRequest request, HttpContext http,
        ServiceAreaService services, CancellationToken ct) =>
        Answer(await services.SetArchivedAsync(Actor(http), id, false, request.Version, ct), StatusCodes.Status200OK);

    private static IResult Answer(ServiceAreaResult result, int success)
    {
        static IResult Conflict(string code) => AdminError.Result(StatusCodes.Status409Conflict, code);
        return result.Status switch
        {
            ServiceAreaStatus.Success => Results.Json(result.Service, statusCode: success),
            ServiceAreaStatus.Forbidden => Results.Forbid(),
            ServiceAreaStatus.NotFound => Results.NotFound(),
            ServiceAreaStatus.AlreadyExists => Conflict(AdminError.AlreadyExists),
            ServiceAreaStatus.LimitReached => Conflict(AdminError.LimitReached),
            ServiceAreaStatus.VersionConflict => Conflict(AdminError.VersionConflict),
            ServiceAreaStatus.Conflict => Conflict(AdminError.Conflict),
            _ => AdminError.Result(StatusCodes.Status400BadRequest, AdminError.InvalidRequest)
        };
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record CreateServiceRequest(string? Name);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record RenameServiceRequest(string? Name, long? Version);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record ServiceVersionRequest(long? Version);
}
