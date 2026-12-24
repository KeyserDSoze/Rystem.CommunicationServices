using System.Globalization;
using System.Security.Claims;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;

namespace Rystem.CommunicationServices.Applications.Email;

public static class ReadinessEndpoints
{
    public static void MapReadinessEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/admin/email/readiness").RequireAuthorization(AdminEndpoints.ReadyPolicy);
        group.MapGet("", Read);
    }

    private static async Task<IResult> Read(HttpContext http, SendReadinessService service, CancellationToken ct)
    {
        var actor = new MembershipActor(
            Guid.Parse(http.User.FindFirstValue(AdminAuthentication.TenantClaim)!),
            Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!),
            long.Parse(http.User.FindFirstValue(AdminAuthentication.VersionClaim)!, CultureInfo.InvariantCulture));
        if (await service.ReadAsync(actor, ct) is not { } readiness) return Results.Forbid();
        return Results.Ok(new
        {
            state = readiness.State == ReadinessState.Ok ? "ready" : Name(readiness.State),
            readiness.PublicApiBaseUrl,
            exampleSenderId = readiness.Example?.Id,
            exampleFrom = readiness.Example?.Address,
            checks = readiness.Checks.Select(x => new { x.Code, state = Name(x.State), x.Reason, x.Until })
        });
    }

    private static string Name(ReadinessState state) => state switch
    {
        ReadinessState.Ok => "ok",
        ReadinessState.Attention => "attention",
        _ => "blocked"
    };
}
