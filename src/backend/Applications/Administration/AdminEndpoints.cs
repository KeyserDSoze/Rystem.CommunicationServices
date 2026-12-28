using System.Security.Claims;
using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Applications.Marketplace;
using Rystem.CommunicationServices.Business.Marketplace;
using Rystem.CommunicationServices.Applications.Email;
using Microsoft.AspNetCore.Antiforgery;
using Rystem.CommunicationServices.Business.Administration;

namespace Rystem.CommunicationServices.Applications.Administration;

public static class AdminEndpoints
{
    public const string ReadyPolicy = "AdministratorPasswordChanged";
    /// <summary>Password replaced; the second factor may still be missing.</summary>
    public const string EnrollmentPolicy = "AdministratorEnrolment";
    public const string PlatformPolicy = "PlatformAdministrator";

    public static void MapAdminEndpoints(this WebApplication app)
    {
        var auth = app.MapGroup("/api/admin/auth");
        auth.MapGet("/csrf", (HttpContext http, IAntiforgery antiforgery) =>
            Results.Ok(new { token = antiforgery.GetAndStoreTokens(http).RequestToken }));
        auth.MapPost("/login", Login).AddEndpointFilter(ValidateCsrf);
        auth.MapGet("/me", async (HttpContext http, CancellationToken ct) => Results.Ok(State(http.User) with
        {
            Marketplace = await MarketplaceAsync(http, Guid.Parse(http.User.FindFirstValue(AdminAuthentication.TenantClaim)!), ct),
            Webhooks = Webhooks(http)
        })).RequireAuthorization();
        auth.MapPost("/password", ChangePassword).RequireAuthorization().AddEndpointFilter(ValidateCsrf);
        auth.MapPost("/logout", Logout).RequireAuthorization().AddEndpointFilter(ValidateCsrf);
        app.MapGet("/api/admin/profile", (HttpContext http) => Results.Ok(State(http.User)))
            .RequireAuthorization(ReadyPolicy);
        app.MapGet("/api/admin/organizations/current", CurrentOrganization).RequireAuthorization(ReadyPolicy);
        app.MapPost("/api/admin/organizations", CreateOrganization).RequireAuthorization(PlatformPolicy).AddEndpointFilter(ValidateCsrf);
        app.MapMfaEndpoints();
        app.MapMembershipEndpoints();
        app.MapReadinessEndpoints();
        app.MapOrganizationAdministrationEndpoints();
        app.MapServiceAreaEndpoints();
        app.MapOrganizationLifecycleEndpoints();
        app.MapDomainEndpoints();
        app.MapDnsProvisioningEndpoints();
        app.MapSenderEndpoints();
        if (EmailTemplatesConfiguration.Enabled(app.Configuration)) app.MapTemplateEndpoints();
        app.MapApiKeyEndpoints();
        app.MapRecipientSuppressionEndpoints();
        app.MapUnsubscribeAdminEndpoints();
        app.MapTransportEndpoints();
        app.MapMessageAdminEndpoints();
        app.MapSendingAdminEndpoints();
        app.MapDeliveryPlatformEndpoints();
        app.MapSenderReadinessEndpoints();
        app.MapWebhookEndpoints();
        app.MapAttachmentPolicyEndpoints();
        if (app.Configuration.GetValue<bool>(Mail.MailConfiguration.Enabled))
        {
            Mail.MailAdminEndpoints.MapMailAdminEndpoints(app);
            Mail.MailIdentityEndpoints.MapMailIdentityEndpoints(app);
        }
    }

    internal static async ValueTask<object?> ValidateCsrf(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (!http.Request.Headers.ContainsKey("X-CSRF-TOKEN")) return AdminError.Result(StatusCodes.Status400BadRequest, AdminError.CsrfInvalid);
        try { await http.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(http); }
        catch (AntiforgeryValidationException) { return AdminError.Result(StatusCodes.Status400BadRequest, AdminError.CsrfInvalid); }
        return await next(context);
    }

    private static async Task<IResult> Login(LoginRequest request, HttpContext http, AdminSessionService sessions,
        AdminClientAddress address, AdminHttpOptions settings, SecondFactorPolicy policy, CancellationToken ct)
    {
        if (!address.TryResolve(http, out var client))
            return AdminError.Result(StatusCodes.Status400BadRequest, AdminError.InvalidRequest);
        var result = await sessions.LoginAsync(request.Username, request.Password, ct, request.TenantId,
            client, http.Request.Cookies[settings.DeviceCookieName], request.Code);
        if (result.Status == LoginStatus.Throttled) return AdminError.TooManyRequests(http);
        if (result.Status != LoginStatus.Success)
            return AdminError.Result(StatusCodes.Status401Unauthorized, result.Status switch
            {
                LoginStatus.MfaRequired => AdminError.MfaRequired,
                LoginStatus.MfaInvalid => AdminError.MfaInvalid,
                _ => AdminError.InvalidCredentials
            });
        await sessions.RevokeAsync(http.Request.Cookies[settings.CookieName], ct);
        http.Response.Cookies.Append(settings.CookieName, result.Token!, settings.Cookie());
        RememberBrowser(http, settings, result.KnownBrowser);
        var admin = result.Administrator!;
        return Results.Ok(new SessionState(admin.TenantId.ToString(), admin.Id.ToString(), admin.Username,
            admin.MustChangePassword, admin.IsBootstrap,
            policy.Required && !result.SecondFactorVerified, result.SecondFactorVerified, "password",
            await MarketplaceAsync(http, admin.TenantId, ct), Webhooks(http)));
    }

    private static async Task<IResult> ChangePassword(PasswordRequest request, HttpContext http,
        AdministratorService administrators, IAdministratorStore accounts, AdminSessionService sessions,
        AdminHttpOptions settings, CancellationToken ct)
    {
        var tenant = Guid.Parse(http.User.FindFirstValue(AdminAuthentication.TenantClaim)!);
        var id = Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        if (!await sessions.ReservePasswordAttemptAsync(id, ct)) return AdminError.TooManyRequests(http);
        if (!await administrators.ChangePasswordAsync(tenant, id, request.OldPassword ?? "", request.NewPassword ?? "", ct))
            return AdminError.Result(StatusCodes.Status400BadRequest, AdminError.PasswordRejected);
        // The change forgot every browser; the one that knew both passwords stays known.
        if (http.User.HasClaim(AdminAuthentication.SecondFactorClaim, "true") &&
            await accounts.FindAsync(tenant, id, ct) is { } changed)
            RememberBrowser(http, settings,
                await sessions.RememberBrowserAsync(changed, http.Request.Cookies[settings.DeviceCookieName], ct));
        await sessions.RevokeAsync(http.Request.Cookies[settings.CookieName], ct);
        http.Response.Cookies.Delete(settings.CookieName, settings.Cookie());
        return Results.NoContent();
    }

    private static void RememberBrowser(HttpContext http, AdminHttpOptions settings, string? value)
    {
        if (value is not null) http.Response.Cookies.Append(settings.DeviceCookieName, value, settings.DeviceCookie());
    }

    private static async Task<IResult> Logout(HttpContext http, AdminSessionService sessions, AdminHttpOptions settings, CancellationToken ct)
    {
        await sessions.RevokeAsync(http.Request.Cookies[settings.CookieName], ct);
        http.Response.Cookies.Delete(settings.CookieName, settings.Cookie());
        return Results.NoContent();
    }

    private static async Task<IResult> CurrentOrganization(HttpContext http, OrganizationService organizations, CancellationToken ct)
    {
        var tenant = Guid.Parse(http.User.FindFirstValue(AdminAuthentication.TenantClaim)!);
        var organization = await organizations.FindAsync(tenant, ct);
        return organization is null ? Results.NotFound() : Results.Ok(organization);
    }

    private static async Task<IResult> CreateOrganization(CreateOrganizationRequest request, HttpContext http,
        OrganizationService organizations, CancellationToken ct)
    {
        var tenant = Guid.Parse(http.User.FindFirstValue(AdminAuthentication.TenantClaim)!);
        var actor = Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var version = long.Parse(http.User.FindFirstValue(AdminAuthentication.VersionClaim)!, System.Globalization.CultureInfo.InvariantCulture);
        var result = await organizations.CreateAsync(tenant, actor, version, request.Name, request.Username, request.InitialPassword, ct);
        return result.Status switch
        {
            OrganizationCreationStatus.Success => Results.Json(result.Organization, statusCode: StatusCodes.Status201Created),
            OrganizationCreationStatus.Forbidden => Results.Forbid(),
            OrganizationCreationStatus.PasswordRejected => AdminError.Result(StatusCodes.Status400BadRequest, AdminError.PasswordRejected),
            _ => Results.BadRequest()
        };
    }

    private static SessionState State(ClaimsPrincipal user) => new(
        user.FindFirstValue(AdminAuthentication.TenantClaim)!,
        user.FindFirstValue(ClaimTypes.NameIdentifier)!,
        user.Identity!.Name!,
        user.FindFirstValue(AdminAuthentication.ChangedClaim) != "true",
        user.FindFirstValue(AdminAuthentication.PlatformClaim) == "true",
        user.FindFirstValue(AdminAuthentication.SecondFactorClaim) != "true",
        user.FindFirstValue(AdminAuthentication.VerifiedClaim) == "true",
        user.FindFirstValue(AdminAuthentication.ProviderClaim)!);

    // Present only where the marketplace is on, so other installations answer as before.
    private static async Task<MarketplaceState?> MarketplaceAsync(HttpContext http, Guid tenant, CancellationToken ct) =>
        MarketplaceRoles.Read(http.RequestServices.GetRequiredService<IConfiguration>()).Portal
            ? new(await http.RequestServices.GetRequiredService<IMarketplaceViewStore>().HasSubscriptionAsync(tenant, ct))
            : null;

    private static bool Webhooks(HttpContext http) =>
        WebhookConfiguration.Administers(http.RequestServices.GetRequiredService<IConfiguration>());

    private sealed record MarketplaceState(bool Subscription);

    private sealed record SessionState(string TenantId, string Id, string Username, bool MustChangePassword,
        bool IsPlatformAdministrator, bool MfaEnrollmentRequired, bool MfaVerified, string Provider,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MarketplaceState? Marketplace = null,
        // Present only where webhooks are on, for the same reason.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Webhooks = false);

    public sealed record CreateOrganizationRequest(string? Name, string? Username, string? InitialPassword)
    {
        public override string ToString() => "CreateOrganizationRequest";
    }
    public sealed record LoginRequest(string? Username, string? Password, Guid? TenantId = null, string? Code = null)
    {
        public override string ToString() => "LoginRequest";
    }
    public sealed record PasswordRequest(string? OldPassword, string? NewPassword)
    {
        public override string ToString() => "PasswordRequest";
    }
}
