using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.Business.Mail.Users;
using Rystem.CommunicationServices.Domains.Mail.Authentication;

namespace Rystem.CommunicationServices.Applications.Mail;

/// <summary>The API of the mail settings page (009-FR-003): a mail user's own app passwords and connection
/// settings, and nothing of anyone else or of the administration.</summary>
public static class MailUserEndpoints
{
    public const string Prefix = "/api/user";
    private const string SessionCookie = "__Host-rystem-mail", StateCookie = "__Host-rystem-mail-state",
        UnlinkedCookie = "__Host-rystem-mail-unlinked", CsrfHeader = "X-CSRF-TOKEN";
    private const string SignInFailed = "sign_in_failed", SignInUnavailable = "sign_in_unavailable";

    public static void MapMailUserEndpoints(this WebApplication app)
    {
        app.UseWhen(http => http.Request.Path.StartsWithSegments(Prefix, StringComparison.OrdinalIgnoreCase), user =>
        {
            user.UseStatusCodePages(context =>
                AdminError.WriteDefaultAsync(context.HttpContext.Response, context.HttpContext.RequestAborted));
            user.Use(async (http, next) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                http.Response.Headers["Referrer-Policy"] = "no-referrer";
                if (!http.Request.IsHttps)
                {
                    http.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }
                await next(http);
            });
        });
        app.MapMailDiscoveryEndpoints();
        var group = app.MapGroup("/api/user").AllowAnonymous();
        group.MapPost("/sign-in/options", Options).AddEndpointFilter(SameOrigin);
        group.MapPost("/invitation", Invitation).AddEndpointFilter(SameOrigin);
        group.MapPost("/oidc/start", Start).AddEndpointFilter(SameOrigin);
        group.MapGet("/oidc/callback", Callback);
        group.MapGet("/oidc/unlinked", Unlinked);
        group.MapGet("/session", Session);
        group.MapPost("/sign-out", SignOut).AddEndpointFilter(SameOrigin);
        group.MapGet("/app-passwords", Passwords);
        group.MapPost("/app-passwords", Create).AddEndpointFilter(SameOrigin);
        group.MapPost("/app-passwords/{id:guid}/revoke", Revoke).AddEndpointFilter(SameOrigin);
    }

    // Browsers name the origin of every change; anything else is not this page.
    private static async ValueTask<object?> SameOrigin(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var request = context.HttpContext.Request;
        var origin = context.HttpContext.RequestServices.GetRequiredService<MailUserSettings>().Origin;
        var site = request.Headers["Sec-Fetch-Site"].ToString();
        return request.Headers.Origin.ToString() == origin && site is "" or "same-origin"
            ? await next(context) : Refused(StatusCodes.Status403Forbidden, AdminError.CsrfInvalid);
    }

    private static async Task<IResult> Options(AddressRequest request, MailUserSignInService signIn, CancellationToken ct) =>
        Results.Ok(new
        {
            providers = (await signIn.ProvidersAsync(request.Address ?? "", ct))
                .Select(x => new { id = x.Rules.ProviderId, name = x.Name })
        });

    private static async Task<IResult> Invitation(InvitationRequest request, HttpContext http, MailUserSignInService signIn,
        MailUserClientAddress clients, CancellationToken ct)
    {
        if (!clients.TryResolve(http, out var client) || client is null) return Refused(400, AdminError.InvalidRequest);
        var result = await signIn.RedeemInvitationAsync(request.Address ?? "", request.Code ?? "", client, ct);
        if (result.Status != SignInStatus.Success)
            return result.Status == SignInStatus.Throttled ? AdminError.TooManyRequests(http)
                : Refused(StatusCodes.Status401Unauthorized, SignInFailed);
        SetSession(http, result.Session!);
        return Results.NoContent();
    }

    private static async Task<IResult> Start(StartRequest request, HttpContext http, MailUserSignInService signIn,
        MailUserClientAddress clients, MailUserSettings page, CancellationToken ct)
    {
        if (!clients.TryResolve(http, out var client) || client is null || request.ProviderId is not { } provider)
            return Refused(400, AdminError.InvalidRequest);
        var start = await signIn.StartAsync(request.Address ?? "", provider, client, page.RedirectUri!, ct);
        switch (start.Status)
        {
            case SignInStatus.Success:
                // Lax: the provider's redirect back is a navigation from another site.
                http.Response.Cookies.Append(StateCookie, start.State!, Cookie(SameSiteMode.Lax, TimeSpan.FromMinutes(10)));
                return Results.Ok(new { url = start.Url });
            case SignInStatus.Throttled: return AdminError.TooManyRequests(http);
            case SignInStatus.Unavailable: return Refused(StatusCodes.Status409Conflict, SignInUnavailable);
            default: return Refused(400, AdminError.InvalidRequest);
        }
    }

    // The provider sends the browser here; the outcome travels to the page in the fragment, which no server sees.
    private static async Task<IResult> Callback(HttpContext http, MailUserSignInService signIn, MailUserClientAddress clients,
        MailUserSettings page, ILogger<MailUserSignInService> logger, CancellationToken ct)
    {
        var query = http.Request.Query;
        static string? One(Microsoft.Extensions.Primitives.StringValues value) => value.Count == 1 ? value[0] : null;
        var browserState = http.Request.Cookies[StateCookie];
        http.Response.Cookies.Delete(StateCookie, Cookie(SameSiteMode.Lax));
        SignInResult result;
        if (!clients.TryResolve(http, out var client) || client is null) result = new(SignInStatus.Failed);
        else result = await signIn.CompleteAsync(One(query["state"]), browserState,
            query.ContainsKey("error") ? null : One(query["code"]), query.ContainsKey("iss") ? One(query["iss"]) ?? "" : null,
            client, page.RedirectUri!, ct);
        if (result.Status != SignInStatus.Success)
            logger.LogInformation("A sign-in with an identity provider ended as {Status}.", result.Status);
        if (result.Status == SignInStatus.Success) SetSession(http, result.Session!);
        // Not in the address: a link could then make a user ask for someone else's identifier to be linked.
        if (result.Status == SignInStatus.NotLinked)
            http.Response.Cookies.Append(UnlinkedCookie, result.Subject!, Cookie(SameSiteMode.Strict, TimeSpan.FromMinutes(10)));
        return Results.Redirect("/user#signin=" + result.Status switch
        {
            SignInStatus.Success => "ok",
            SignInStatus.NotLinked => "not_linked",
            SignInStatus.Unavailable => "unavailable",
            _ => "failed"
        });
    }

    private static IResult Unlinked(HttpContext http)
    {
        if (http.Request.Cookies[UnlinkedCookie] is not { Length: > 0 and <= 255 } subject)
            return Refused(404, AdminError.NotFound);
        http.Response.Cookies.Delete(UnlinkedCookie, Cookie(SameSiteMode.Strict));
        return Results.Ok(new { subject });
    }

    private static async Task<IResult> Session(HttpContext http, IMailUserStore store, MailClientHosts hosts, CancellationToken ct)
    {
        if (await SignedInAsync(http, store, ct) is not { } signedIn) return Unauthorized();
        var (session, token, _) = signedIn;
        return Results.Ok(new
        {
            address = session.Address, displayName = session.DisplayName,
            method = session.Invited ? "invitation" : "identity_provider", expiresAt = session.Expires,
            csrfToken = MailUserSignInService.CsrfToken(token), connection = MailAdminEndpoints.ConnectionSettings(hosts)
        });
    }

    private static async Task<IResult> SignOut(HttpContext http, IMailUserStore store, CancellationToken ct)
    {
        if (await SignedInAsync(http, store, ct) is not { } signedIn) return Unauthorized();
        if (!Csrf(http, signedIn.Token)) return Refused(StatusCodes.Status403Forbidden, AdminError.CsrfInvalid);
        await store.EndAsync(signedIn.Digest, ct);
        http.Response.Cookies.Delete(SessionCookie, Cookie(SameSiteMode.Strict));
        return Results.NoContent();
    }

    private static async Task<IResult> Passwords(HttpContext http, IMailUserStore store, CancellationToken ct) =>
        await SignedInAsync(http, store, ct) is { } signedIn
            ? Results.Ok(new { appPasswords = await store.PasswordsAsync(signedIn.Digest, ct) }) : Unauthorized();

    private static async Task<IResult> Create(PasswordRequest request, HttpContext http, IMailUserStore store, CancellationToken ct)
    {
        if (await SignedInAsync(http, store, ct) is not { } signedIn) return Unauthorized();
        if (!Csrf(http, signedIn.Token)) return Refused(StatusCodes.Status403Forbidden, AdminError.CsrfInvalid);
        if (MailScopeNames.Parse(request.Scopes) is not { } scopes) return Refused(400, AdminError.InvalidRequest);
        var (outcome, id, password) = await store.CreatePasswordAsync(signedIn.Digest, request.Name, scopes,
            request.ExpiresInDays, signedIn.Session.Invited, ct);
        return outcome == MailOutcome.Success
            ? Results.Json(new { id, password }, statusCode: StatusCodes.Status201Created) : Failure(outcome);
    }

    private static async Task<IResult> Revoke(Guid id, HttpContext http, IMailUserStore store, CancellationToken ct)
    {
        if (await SignedInAsync(http, store, ct) is not { } signedIn) return Unauthorized();
        if (!Csrf(http, signedIn.Token)) return Refused(StatusCodes.Status403Forbidden, AdminError.CsrfInvalid);
        var outcome = await store.RevokePasswordAsync(signedIn.Digest, id, ct);
        return outcome == MailOutcome.Success ? Results.NoContent() : Failure(outcome);
    }

    private static async Task<(MailUserSession Session, string Token, byte[] Digest)?> SignedInAsync(HttpContext http,
        IMailUserStore store, CancellationToken ct)
    {
        var token = http.Request.Cookies[SessionCookie];
        if (MailUserSignInService.SessionDigest(token) is not { } digest) return null;
        return await store.SessionAsync(digest, ct) is { } session ? (session, token!, digest) : null;
    }

    private static bool Csrf(HttpContext http, string token) => CryptographicOperations.FixedTimeEquals(
        Encoding.UTF8.GetBytes(http.Request.Headers[CsrfHeader].ToString()),
        Encoding.UTF8.GetBytes(MailUserSignInService.CsrfToken(token)));

    private static void SetSession(HttpContext http, string token) =>
        http.Response.Cookies.Append(SessionCookie, token, Cookie(SameSiteMode.Strict));

    private static CookieOptions Cookie(SameSiteMode sameSite, TimeSpan? lifetime = null) =>
        new() { HttpOnly = true, Secure = true, SameSite = sameSite, Path = "/", MaxAge = lifetime, IsEssential = true };

    private static IResult Unauthorized() => Refused(StatusCodes.Status401Unauthorized, AdminError.Unauthorized);

    private static IResult Refused(int status, string code) => AdminError.Result(status, code);

    private static IResult Failure(MailOutcome outcome) => outcome switch
    {
        MailOutcome.Forbidden => Unauthorized(),
        MailOutcome.NotFound => Refused(404, AdminError.NotFound),
        MailOutcome.LimitReached => Refused(409, AdminError.LimitReached),
        MailOutcome.NoticeUnavailable => Refused(409, AdminError.MailNoticeUnavailable),
        _ => Refused(400, AdminError.InvalidRequest)
    };

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record AddressRequest(string? Address);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record InvitationRequest(string? Address, string? Code);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record StartRequest(string? Address, Guid? ProviderId);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record PasswordRequest(string? Name, string[]? Scopes, int? ExpiresInDays);
}
