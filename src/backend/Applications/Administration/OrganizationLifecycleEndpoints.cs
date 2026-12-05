using System.Globalization;
using System.Security.Claims;
using Rystem.CommunicationServices.Business.Administration;

namespace Rystem.CommunicationServices.Applications.Administration;

public static class OrganizationLifecycleEndpoints
{
    public static void MapOrganizationLifecycleEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/admin/organizations").RequireAuthorization(AdminEndpoints.PlatformPolicy);
        group.MapGet("", List);
        group.MapPost("/{id:guid}/active", SetActive).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
    }

    private static MembershipActor Actor(HttpContext http) => new(
        Guid.Parse(http.User.FindFirstValue(AdminAuthentication.TenantClaim)!),
        Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!),
        long.Parse(http.User.FindFirstValue(AdminAuthentication.VersionClaim)!, CultureInfo.InvariantCulture));

    private static async Task<IResult> List(Guid? after, int? limit, HttpContext http, OrganizationLifecycleService service, CancellationToken ct)
    {
        var count = limit ?? 50;
        if (count is < 1 or > 100) return Results.BadRequest();
        return Results.Ok(await service.ListAsync(Actor(http), after, count, ct));
    }

    private static async Task<IResult> SetActive(Guid id, ActiveRequest request, HttpContext http,
        OrganizationLifecycleService service, CancellationToken ct)
    {
        if (request.Active is not bool active) return Results.BadRequest();
        return await service.SetActiveAsync(Actor(http), id, active, ct) switch
        {
            OrganizationLifecycleStatus.Success => Results.NoContent(),
            OrganizationLifecycleStatus.NotFound => Results.NotFound(),
            OrganizationLifecycleStatus.Conflict => Results.Conflict(),
            _ => Results.Forbid()
        };
    }

    public sealed record ActiveRequest(bool? Active);
}
