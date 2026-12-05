using System.Globalization;
using System.Security.Claims;
using Rystem.CommunicationServices.Business.Administration;

namespace Rystem.CommunicationServices.Applications.Administration;

public static class OrganizationAdministrationEndpoints
{
    public static void MapOrganizationAdministrationEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/admin/organizations/current").RequireAuthorization(AdminEndpoints.ReadyPolicy);
        group.MapGet("/audit", Audit);
        group.MapPost("/name", Rename).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
    }

    private static MembershipActor Actor(HttpContext http) => new(
        Guid.Parse(http.User.FindFirstValue(AdminAuthentication.TenantClaim)!),
        Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!),
        long.Parse(http.User.FindFirstValue(AdminAuthentication.VersionClaim)!, CultureInfo.InvariantCulture));

    private static async Task<IResult> Audit(int? limit, HttpContext http, OrganizationAdministrationService service, CancellationToken ct)
    {
        var count = limit ?? 50;
        if (count is < 1 or > 100) return Results.BadRequest();
        return Results.Ok(await service.ListAuditAsync(Actor(http).TenantId, count, ct));
    }

    private static async Task<IResult> Rename(RenameRequest request, HttpContext http,
        OrganizationAdministrationService service, CancellationToken ct) =>
        await service.RenameAsync(Actor(http), request.Name, ct) switch
        {
            RenameStatus.Success => Results.NoContent(),
            RenameStatus.Forbidden => Results.Forbid(),
            _ => Results.BadRequest()
        };

    public sealed record RenameRequest(string? Name);
}
