using System.Globalization;
using System.Security.Claims;
using Rystem.CommunicationServices.Business.Administration;

namespace Rystem.CommunicationServices.Applications.Administration;

public static class MembershipEndpoints
{
    public static void MapMembershipEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/admin/organizations/current/administrators")
            .RequireAuthorization(AdminEndpoints.ReadyPolicy);
        group.MapGet("", List);
        group.MapPost("", Create).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/{id:guid}/enabled", SetEnabled).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/{id:guid}/reset", Reset).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
    }

    private static MembershipActor Actor(HttpContext http) => new(
        Guid.Parse(http.User.FindFirstValue(AdminAuthentication.TenantClaim)!),
        Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!),
        long.Parse(http.User.FindFirstValue(AdminAuthentication.VersionClaim)!, CultureInfo.InvariantCulture));

    private static async Task<IResult> List(HttpContext http, MembershipService service, CancellationToken ct) =>
        Results.Ok(await service.ListAsync(Actor(http).TenantId, ct));

    private static async Task<IResult> Create(CreateRequest request, HttpContext http, MembershipService service, CancellationToken ct)
    {
        var result = await service.CreateAsync(Actor(http), request.Username, request.InitialPassword, ct);
        return result.Status switch
        {
            MembershipStatus.Success => Results.Json(result.Member, statusCode: StatusCodes.Status201Created),
            // Creation conflicts only on the username.
            MembershipStatus.Conflict => AdminError.Result(StatusCodes.Status409Conflict, AdminError.AlreadyExists),
            _ => Status(result.Status)
        };
    }

    private static async Task<IResult> SetEnabled(Guid id, EnabledRequest request, HttpContext http,
        MembershipService service, CancellationToken ct)
    {
        if (request.Enabled is not bool enabled) return Results.BadRequest();
        return Status(await service.SetEnabledAsync(Actor(http), id, enabled, ct));
    }

    private static async Task<IResult> Reset(Guid id, ResetRequest request, HttpContext http,
        MembershipService service, CancellationToken ct)
    {
        var status = await service.ResetPasswordAsync(Actor(http), id, request.TemporaryPassword, request.Code, ct);
        return status == MembershipStatus.Throttled ? AdminError.TooManyRequests(http) : Status(status);
    }

    private static IResult Status(MembershipStatus status) => status switch
    {
        MembershipStatus.Success => Results.NoContent(),
        MembershipStatus.Conflict => AdminError.Result(StatusCodes.Status409Conflict, AdminError.LastAdministrator),
        MembershipStatus.NotFound => Results.NotFound(),
        MembershipStatus.Forbidden => Results.Forbid(),
        MembershipStatus.PasswordRejected => AdminError.Result(StatusCodes.Status400BadRequest, AdminError.PasswordRejected),
        // 400, not 401: the session is still good, only the confirmation was wrong.
        MembershipStatus.CodeRejected => AdminError.Result(StatusCodes.Status400BadRequest, AdminError.MfaInvalid),
        _ => Results.BadRequest()
    };

    public sealed record CreateRequest(string? Username, string? InitialPassword)
    {
        public override string ToString() => "CreateRequest";
    }
    public sealed record EnabledRequest(bool? Enabled);
    public sealed record ResetRequest(string? TemporaryPassword, string? Code = null)
    {
        public override string ToString() => "ResetRequest";
    }
}
