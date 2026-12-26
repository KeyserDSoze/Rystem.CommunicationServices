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
    /// <summary>"true" when nothing is missing: a code was proved, or no second factor is required here.</summary>
    public const string SecondFactorClaim = "second_factor";
    public const string VerifiedClaim = "second_factor_verified";
    /// <summary>"entra" for an account of Microsoft Entra ID, "password" otherwise.</summary>
    public const string ProviderClaim = "sign_in_provider";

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
        var session = await Context.RequestServices.GetRequiredService<AdminSessionService>().FindAsync(token, Context.RequestAborted);
        if (session is null) return AuthenticateResult.NoResult();
        var admin = session.Administrator;
        var complete = session.SecondFactorVerified ||
            !Context.RequestServices.GetRequiredService<SecondFactorPolicy>().Required;
        var identity = new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, admin.Id.ToString()),
            new Claim(ClaimTypes.Name, admin.Username),
            new Claim(TenantClaim, admin.TenantId.ToString()),
            new Claim(ChangedClaim, admin.MustChangePassword ? "false" : "true"),
            new Claim(PlatformClaim, admin.IsBootstrap ? "true" : "false"),
            new Claim(SecondFactorClaim, complete ? "true" : "false"),
            new Claim(VerifiedClaim, session.SecondFactorVerified ? "true" : "false"),
            new Claim(ProviderClaim, admin.IsExternal ? "entra" : "password"),
            new Claim(VersionClaim, admin.Version.ToString(System.Globalization.CultureInfo.InvariantCulture))
        }, SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }
}
