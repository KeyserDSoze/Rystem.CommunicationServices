using System.Globalization;
using System.Security.Claims;
using Rystem.CommunicationServices.Business.Administration;

namespace Rystem.CommunicationServices.Applications.Administration;

/// <summary>Second factor of the signed-in account. Secrets and recovery codes appear in one response only.</summary>
public static class MfaEndpoints
{
    public static void MapMfaEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/admin/auth/mfa").RequireAuthorization(AdminEndpoints.EnrollmentPolicy);
        group.MapGet("", Status);
        group.MapPost("/enrollment", Start).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/confirm", Confirm).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/recovery-codes", Regenerate).RequireAuthorization(AdminEndpoints.ReadyPolicy)
            .AddEndpointFilter(AdminEndpoints.ValidateCsrf);
    }

    private static (Guid Tenant, Guid Id, long Version) Actor(HttpContext http) => (
        Guid.Parse(http.User.FindFirstValue(AdminAuthentication.TenantClaim)!),
        Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!),
        long.Parse(http.User.FindFirstValue(AdminAuthentication.VersionClaim)!, CultureInfo.InvariantCulture));

    private static async Task<IResult> Status(HttpContext http, MfaService mfa, CancellationToken ct)
    {
        var actor = Actor(http);
        var factor = await mfa.FindAsync(actor.Tenant, actor.Id, ct);
        var enrolled = factor?.Secret is not null;
        return Results.Ok(new { enrolled, recoveryCodesRemaining = enrolled ? factor!.RecoveryCodesRemaining : 0 });
    }

    private static async Task<IResult> Start(ConfirmationRequest request, HttpContext http, MfaService mfa, CancellationToken ct)
    {
        var actor = Actor(http);
        var result = await mfa.StartAsync(actor.Tenant, actor.Id, actor.Version, request.Password, request.Code, ct);
        return result.Status == MfaStatus.Success ? Results.Ok(result.Enrolment) : Refused(http, result.Status);
    }

    private static async Task<IResult> Confirm(CodeRequest request, HttpContext http, MfaService mfa,
        AdminHttpOptions settings, CancellationToken ct)
    {
        var actor = Actor(http);
        var result = await mfa.ConfirmAsync(actor.Tenant, actor.Id, actor.Version, request.Code, ct);
        if (result.Status != MfaStatus.Success) return Refused(http, result.Status);
        // Every session of the account ended, this one included.
        http.Response.Cookies.Delete(settings.CookieName, settings.Cookie());
        return Results.Ok(new { result.RecoveryCodes });
    }

    private static async Task<IResult> Regenerate(ConfirmationRequest request, HttpContext http, MfaService mfa,
        CancellationToken ct)
    {
        var actor = Actor(http);
        var result = await mfa.RegenerateAsync(actor.Tenant, actor.Id, actor.Version, request.Password, request.Code, ct);
        return result.Status == MfaStatus.Success ? Results.Ok(new { result.RecoveryCodes }) : Refused(http, result.Status);
    }

    private static IResult Refused(HttpContext http, MfaStatus status) => status switch
    {
        MfaStatus.PasswordRejected => AdminError.Result(StatusCodes.Status400BadRequest, AdminError.PasswordRejected),
        MfaStatus.CodeRejected => AdminError.Result(StatusCodes.Status400BadRequest, AdminError.MfaInvalid),
        MfaStatus.Throttled => AdminError.TooManyRequests(http),
        _ => Results.Forbid()
    };

    public sealed record ConfirmationRequest(string? Password = null, string? Code = null)
    {
        public override string ToString() => "ConfirmationRequest";
    }
    public sealed record CodeRequest(string? Code = null)
    {
        public override string ToString() => "CodeRequest";
    }
}
