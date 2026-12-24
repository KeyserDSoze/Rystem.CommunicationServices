using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Administration;

namespace Rystem.CommunicationServices.Applications.Administration;

public sealed record AdminHttpOptions(bool Development)
{
    public string CookieName => Development ? "rystem-dev-session" : "__Host-rystem-session";
    public CookieOptions Cookie() => new()
    {
        HttpOnly = true, Secure = !Development, SameSite = SameSiteMode.Strict, Path = "/",
        IsEssential = true
    };

    public string DeviceCookieName => Development ? "rystem-dev-device" : "__Host-rystem-device";
    public CookieOptions DeviceCookie()
    {
        var options = Cookie();
        options.MaxAge = TimeSpan.FromDays(90);
        return options;
    }
}

public sealed class AdminAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
    UrlEncoder encoder, AdminHttpOptions settings)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "AdminSession";
    public const string TenantClaim = "tenant";
    public const string ChangedClaim = "password_changed";
    public const string PlatformClaim = "platform_admin";
    public const string VersionClaim = "credential_version";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        // Never resolve an admin session outside mapped administrative routes or profiles.
        if (!Request.Path.StartsWithSegments("/api/admin",StringComparison.OrdinalIgnoreCase) ||
            Context.RequestServices.GetRequiredService<IConfiguration>()["HostRuntime:Profile"] is not (null or "Combined" or "Administration"))
            return AuthenticateResult.NoResult();
        if (!Request.Cookies.TryGetValue(settings.CookieName, out var token) || token is not { Length: 64 })
            return AuthenticateResult.NoResult();
        if (!Context.RequestServices.GetRequiredService<IConfiguration>().GetValue("Administration:Enabled", true))
            return AuthenticateResult.NoResult();
        var admin = await Context.RequestServices.GetRequiredService<AdminSessionService>().FindAsync(token, Context.RequestAborted);
        if (admin is null) return AuthenticateResult.NoResult();
        var identity = new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, admin.Id.ToString()),
            new Claim(ClaimTypes.Name, admin.Username),
            new Claim(TenantClaim, admin.TenantId.ToString()),
            new Claim(ChangedClaim, admin.MustChangePassword ? "false" : "true"),
            new Claim(PlatformClaim, admin.IsBootstrap ? "true" : "false"),
            new Claim(VersionClaim, admin.Version.ToString(System.Globalization.CultureInfo.InvariantCulture))
        }, SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }

    public static object PublicState(Administrator admin) =>
        new { admin.TenantId, admin.Id, admin.Username, admin.MustChangePassword, isPlatformAdministrator = admin.IsBootstrap };
}
