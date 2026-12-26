using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Marketplace;
using Rystem.CommunicationServices.Domains.Administration;

namespace Rystem.CommunicationServices.Applications.Marketplace;

/// <summary>Where Microsoft Entra ID sends the browser back.</summary>
public sealed record EntraRedirect(string Uri);

/// <summary>Sign-in of customer administrators with Microsoft Entra ID (013-AC-07, AC-08). What has to survive between
/// requests stays in short-lived protected cookies, so any replica can finish.</summary>
public static class EntraEndpoints
{
    public const string Prefix = "/api/admin/auth/entra";
    private const string Protection = "Rystem.EntraSignIn.v1";
    private const int MaximumCode = 4096;
    private static readonly TimeSpan SignInTime = TimeSpan.FromMinutes(10), ChoiceTime = TimeSpan.FromMinutes(5);

    // Bound to the browser that started: its state, nonce and PKCE verifier.
    private sealed record Started(string State, string Nonce, string Verifier);
    // A proved identity that still has to choose an organization or enter a code.
    private sealed record Pending(Guid EntraTenantId, Guid EntraObjectId, bool MultiFactor, Guid? OrganizationId,
        DateTimeOffset ExpiresAt)
    {
        public EntraIdentity Identity() => new(EntraTenantId, EntraObjectId, MultiFactor);
    }

    /// <summary>Whether the sign-in page offers Microsoft. Answered with the marketplace off too.</summary>
    public static void MapEntraStatus(this WebApplication app, bool enabled) =>
        app.MapGet("/api/admin/auth/entra", () => Results.Ok(new { enabled }));

    public static void MapEntraSignIn(this WebApplication app)
    {
        // Literal routes: the edge's route contract reads them.
        var auth = app.MapGroup("/api/admin/auth/entra");
        auth.MapPost("/start", Start).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        auth.MapGet("/callback", Callback);
        auth.MapGet("/pending", Waiting);
        auth.MapPost("/select", Select).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        auth.MapPost("/second-factor", SecondFactor).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        auth.MapPost("/cancel", Cancel).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        app.MapPost("/api/admin/organizations/current/administrators/entra", AddColleague)
            .RequireAuthorization(AdminEndpoints.ReadyPolicy).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
    }

    private static string StateCookie(AdminHttpOptions settings) =>
        settings.Development ? "rystem-dev-entra" : "__Host-rystem-entra";

    private static string PendingCookie(AdminHttpOptions settings) => StateCookie(settings) + "-pending";

    // Lax: the way back from Microsoft is a navigation from another site.
    private static CookieOptions StateOptions(AdminHttpOptions settings)
    {
        var options = settings.Cookie();
        options.SameSite = SameSiteMode.Lax;
        options.MaxAge = SignInTime;
        return options;
    }

    private static CookieOptions PendingOptions(AdminHttpOptions settings) => settings.Cookie();

    private static string Random() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    private static string Seal<T>(IDataProtectionProvider provider, string purpose, T value, TimeSpan lifetime) =>
        provider.CreateProtector(Protection, purpose).ToTimeLimitedDataProtector()
            .Protect(JsonSerializer.Serialize(value), lifetime);

    private static T? Open<T>(IDataProtectionProvider provider, string purpose, string? sealedValue) where T : class
    {
        if (sealedValue is not { Length: > 0 and <= 4000 }) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(
                provider.CreateProtector(Protection, purpose).ToTimeLimitedDataProtector().Unprotect(sealedValue));
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException) { return null; }
    }

    private static IResult Start(HttpContext http, IEntraClient entra, EntraRedirect redirect,
        IDataProtectionProvider protection, AdminHttpOptions settings)
    {
        var started = new Started(Random(), Random(), Random());
        http.Response.Cookies.Append(StateCookie(settings), Seal(protection, "state", started, SignInTime),
            StateOptions(settings));
        var challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(started.Verifier)));
        return Results.Ok(new { url = entra.AuthorizationUrl(started.State, started.Nonce, challenge, redirect.Uri) });
    }

    // The outcome travels as one fixed word: nothing Microsoft or the visitor sent is echoed.
    private static async Task<IResult> Callback(HttpContext http, IEntraClient entra, EntraRedirect redirect,
        EntraSignInService signIn, AdminSessionService sessions, AdminClientAddress address,
        IDataProtectionProvider protection, AdminHttpOptions settings, ILogger<EntraSignInService> logger,
        TimeProvider time, CancellationToken ct)
    {
        static string? One(Microsoft.Extensions.Primitives.StringValues value) => value.Count == 1 ? value[0] : null;
        var query = http.Request.Query;
        var started = Open<Started>(protection, "state", http.Request.Cookies[StateCookie(settings)]);
        http.Response.Cookies.Delete(StateCookie(settings), StateOptions(settings));
        http.Response.Cookies.Delete(PendingCookie(settings), PendingOptions(settings));
        var code = One(query["code"]);
        if (started is null || One(query["state"]) is not { } state || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(state), Encoding.UTF8.GetBytes(started.State)) ||
            query.ContainsKey("error") || code is not { Length: > 0 and <= MaximumCode } ||
            !address.TryResolve(http, out var client) ||
            !await sessions.ReserveSourceAttemptAsync(client, ct))
            return Landing("failed");
        if (await entra.RedeemAsync(code, started.Verifier, started.Nonce, redirect.Uri, ct) is not { } identity)
        {
            logger.LogInformation("A sign-in with Microsoft Entra ID was refused.");
            return Landing("failed");
        }
        var outcome = await signIn.SignInAsync(identity, null, null, client, http.Request.Cookies[settings.DeviceCookieName], ct);
        if (outcome.Step == EntraStep.SignedIn)
        {
            await SignedInAsync(http, sessions, settings, outcome.Login!, ct);
            return Landing("signed-in");
        }
        if (outcome.Step is EntraStep.SecondFactor or EntraStep.Choose or EntraStep.Unknown)
            Keep(http, protection, settings, time, new(identity.TenantId, identity.ObjectId, identity.MultiFactor,
                outcome.OrganizationId, time.GetUtcNow() + ChoiceTime));
        return Landing(outcome.Step switch
        {
            EntraStep.SecondFactor => "code",
            EntraStep.Choose => "choose",
            EntraStep.Unknown => "unknown",
            _ => "failed"
        });
    }

    private static IResult Landing(string outcome) => Results.Redirect("/?entra=" + outcome);

    // What is left of the five minutes after Microsoft: trying again does not start them over.
    private static void Keep(HttpContext http, IDataProtectionProvider protection, AdminHttpOptions settings,
        TimeProvider time, Pending pending)
    {
        var left = pending.ExpiresAt - time.GetUtcNow();
        if (left <= TimeSpan.Zero) return;
        var options = PendingOptions(settings);
        options.MaxAge = left;
        http.Response.Cookies.Append(PendingCookie(settings), Seal(protection, "pending", pending, left), options);
    }

    private static Pending? Read(HttpContext http, IDataProtectionProvider protection, AdminHttpOptions settings,
        TimeProvider time) =>
        Open<Pending>(protection, "pending", http.Request.Cookies[PendingCookie(settings)]) is { } pending &&
        pending.ExpiresAt > time.GetUtcNow() ? pending : null;

    private static IResult Cancel(HttpContext http, AdminHttpOptions settings)
    {
        http.Response.Cookies.Delete(PendingCookie(settings), PendingOptions(settings));
        return Results.NoContent();
    }

    private static async Task SignedInAsync(HttpContext http, AdminSessionService sessions, AdminHttpOptions settings,
        AdminLoginResult login, CancellationToken ct)
    {
        await sessions.RevokeAsync(http.Request.Cookies[settings.CookieName], ct);
        http.Response.Cookies.Append(settings.CookieName, login.Token!, settings.Cookie());
        if (login.KnownBrowser is { } known)
            http.Response.Cookies.Append(settings.DeviceCookieName, known, settings.DeviceCookie());
        http.Response.Cookies.Delete(PendingCookie(settings), PendingOptions(settings));
    }

    private static async Task<IResult> Waiting(HttpContext http, EntraSignInService signIn,
        IDataProtectionProvider protection, AdminHttpOptions settings, TimeProvider time, CancellationToken ct)
    {
        if (Read(http, protection, settings, time) is not { } pending) return Results.NotFound();
        var accounts = await signIn.AccountsAsync(pending.Identity(), ct);
        var step = accounts.Count == 0 ? "unknown" : pending.OrganizationId is null && accounts.Count > 1 ? "choose" : "code";
        return Results.Ok(new
        {
            step,
            // The visitor's own identifiers, to give to the administrator who can add them.
            entraTenantId = pending.EntraTenantId, entraObjectId = pending.EntraObjectId,
            organizations = step == "choose"
                ? accounts.Select(x => new { id = x.OrganizationId, name = x.OrganizationName }).ToArray() : []
        });
    }

    private static Task<IResult> Select(SelectRequest request, HttpContext http, EntraSignInService signIn,
        AdminSessionService sessions, AdminClientAddress address, IDataProtectionProvider protection,
        AdminHttpOptions settings, TimeProvider time, CancellationToken ct)
    {
        var pending = Read(http, protection, settings, time);
        return ContinueAsync(pending is { OrganizationId: null } ? pending : null, request.OrganizationId, null,
            http, signIn, sessions, address, protection, settings, time, ct);
    }

    private static Task<IResult> SecondFactor(CodeRequest request, HttpContext http, EntraSignInService signIn,
        AdminSessionService sessions, AdminClientAddress address, IDataProtectionProvider protection,
        AdminHttpOptions settings, TimeProvider time, CancellationToken ct)
    {
        var pending = Read(http, protection, settings, time);
        return ContinueAsync(pending, pending?.OrganizationId, request.Code, http, signIn, sessions, address, protection,
            settings, time, ct);
    }

    private static async Task<IResult> ContinueAsync(Pending? pending, Guid? organization, string? code, HttpContext http,
        EntraSignInService signIn, AdminSessionService sessions, AdminClientAddress address,
        IDataProtectionProvider protection, AdminHttpOptions settings, TimeProvider time, CancellationToken ct)
    {
        var unauthorized = AdminError.Result(StatusCodes.Status401Unauthorized, AdminError.Unauthorized);
        if (pending is null || organization is null) return unauthorized;
        if (!address.TryResolve(http, out var client))
            return AdminError.Result(StatusCodes.Status400BadRequest, AdminError.InvalidRequest);
        var outcome = await signIn.SignInAsync(pending.Identity(), organization, code, client,
            http.Request.Cookies[settings.DeviceCookieName], ct);
        switch (outcome.Step)
        {
            case EntraStep.SignedIn:
                await SignedInAsync(http, sessions, settings, outcome.Login!, ct);
                return Results.NoContent();
            case EntraStep.SecondFactor:
                Keep(http, protection, settings, time, pending with { OrganizationId = organization });
                return AdminError.Result(StatusCodes.Status401Unauthorized, AdminError.MfaRequired);
            case EntraStep.WrongCode:
                return AdminError.Result(StatusCodes.Status401Unauthorized, AdminError.MfaInvalid);
            case EntraStep.Throttled:
                return AdminError.TooManyRequests(http);
            default:
                return unauthorized;
        }
    }

    private static async Task<IResult> AddColleague(ColleagueRequest request, HttpContext http, MembershipService members,
        CancellationToken ct)
    {
        var actor = new MembershipActor(
            Guid.Parse(http.User.FindFirstValue(AdminAuthentication.TenantClaim)!),
            Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!),
            long.Parse(http.User.FindFirstValue(AdminAuthentication.VersionClaim)!, CultureInfo.InvariantCulture));
        var result = await members.CreateEntraAsync(actor, request.ObjectId ?? Guid.Empty, request.Label, ct);
        return result.Status switch
        {
            MembershipStatus.Success => Results.Json(result.Member, statusCode: StatusCodes.Status201Created),
            MembershipStatus.Conflict => AdminError.Result(StatusCodes.Status409Conflict, AdminError.AlreadyExists),
            MembershipStatus.NotFound => Results.NotFound(),
            MembershipStatus.Forbidden => Results.Forbid(),
            _ => AdminError.Result(StatusCodes.Status400BadRequest, AdminError.InvalidRequest)
        };
    }

    public sealed record SelectRequest(Guid? OrganizationId);
    public sealed record CodeRequest(string? Code)
    {
        public override string ToString() => "CodeRequest";
    }
    public sealed record ColleagueRequest(Guid? ObjectId, string? Label)
    {
        public override string ToString() => "ColleagueRequest [redacted]";
    }
}
