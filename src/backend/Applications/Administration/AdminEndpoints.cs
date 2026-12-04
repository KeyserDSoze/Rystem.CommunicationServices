using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Rystem.CommunicationServices.Business.Administration;

namespace Rystem.CommunicationServices.Applications.Administration;

public static class AdminEndpoints
{
    public const string ReadyPolicy = "AdministratorPasswordChanged";

    public static void MapAdminEndpoints(this WebApplication app)
    {
        var auth = app.MapGroup("/api/admin/auth");
        auth.MapGet("/csrf", (HttpContext http, IAntiforgery antiforgery) =>
            Results.Ok(new { token = antiforgery.GetAndStoreTokens(http).RequestToken }));
        auth.MapPost("/login", Login).AddEndpointFilter(ValidateCsrf);
        auth.MapGet("/me", (HttpContext http) => Results.Ok(State(http.User))).RequireAuthorization();
        auth.MapPost("/password", ChangePassword).RequireAuthorization().AddEndpointFilter(ValidateCsrf);
        auth.MapPost("/logout", Logout).RequireAuthorization().AddEndpointFilter(ValidateCsrf);
        app.MapGet("/api/admin/profile", (HttpContext http) => Results.Ok(State(http.User)))
            .RequireAuthorization(ReadyPolicy);
    }

    private static async ValueTask<object?> ValidateCsrf(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (!http.Request.Headers.ContainsKey("X-CSRF-TOKEN")) return Results.BadRequest();
        try { await http.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(http); }
        catch (AntiforgeryValidationException) { return Results.BadRequest(); }
        return await next(context);
    }

    private static async Task<IResult> Login(LoginRequest request, HttpContext http, AdminSessionService sessions,
        AdminHttpOptions settings, CancellationToken ct)
    {
        var result = await sessions.LoginAsync(request.Username, request.Password, ct);
        if (result.Status == LoginStatus.Throttled) return Throttled(http);
        if (result.Status != LoginStatus.Success) return Results.Unauthorized();
        await sessions.RevokeAsync(http.Request.Cookies[settings.CookieName], ct);
        http.Response.Cookies.Append(settings.CookieName, result.Token!, settings.Cookie());
        return Results.Ok(AdminAuthentication.PublicState(result.Administrator!));
    }

    private static async Task<IResult> ChangePassword(PasswordRequest request, HttpContext http,
        AdministratorService administrators, AdminSessionService sessions, AdminHttpOptions settings, CancellationToken ct)
    {
        var tenant = Guid.Parse(http.User.FindFirstValue(AdminAuthentication.TenantClaim)!);
        var id = Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        if (!await sessions.ReservePasswordAttemptAsync(id, ct)) return Throttled(http);
        if (!await administrators.ChangePasswordAsync(tenant, id, request.OldPassword ?? "", request.NewPassword ?? "", ct))
            return Results.BadRequest();
        await sessions.RevokeAsync(http.Request.Cookies[settings.CookieName], ct);
        http.Response.Cookies.Delete(settings.CookieName, settings.Cookie());
        return Results.NoContent();
    }

    private static async Task<IResult> Logout(HttpContext http, AdminSessionService sessions, AdminHttpOptions settings, CancellationToken ct)
    {
        await sessions.RevokeAsync(http.Request.Cookies[settings.CookieName], ct);
        http.Response.Cookies.Delete(settings.CookieName, settings.Cookie());
        return Results.NoContent();
    }

    private static IResult Throttled(HttpContext http)
    {
        http.Response.Headers.RetryAfter = "60";
        return Results.StatusCode(StatusCodes.Status429TooManyRequests);
    }

    private static object State(ClaimsPrincipal user) => new
    {
        tenantId = user.FindFirstValue(AdminAuthentication.TenantClaim),
        id = user.FindFirstValue(ClaimTypes.NameIdentifier),
        username = user.Identity!.Name,
        mustChangePassword = user.FindFirstValue(AdminAuthentication.ChangedClaim) != "true"
    };

    public sealed record LoginRequest(string? Username, string? Password)
    {
        public override string ToString() => "LoginRequest";
    }
    public sealed record PasswordRequest(string? OldPassword, string? NewPassword)
    {
        public override string ToString() => "PasswordRequest";
    }
}
