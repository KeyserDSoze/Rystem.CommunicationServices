using System.Text.Json.Serialization;
using System.Globalization;
using System.Security.Claims;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;

namespace Rystem.CommunicationServices.Applications.Email;

public static class DomainEndpoints
{
    public static void MapDomainEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/admin/email/domains").RequireAuthorization(AdminEndpoints.ReadyPolicy);
        group.MapGet("", List);
        if (app.Configuration.GetValue<bool>("EmailDkim:Enabled"))
        {
            group.MapGet("/{id:guid}/dkim", ListDkim);
            group.MapPost("/{id:guid}/dkim", CreateDkim).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
            group.MapPost("/{id:guid}/dkim/{keyId:guid}/verify", VerifyDkim).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
            group.MapPost("/{id:guid}/dkim/{keyId:guid}/activate", ActivateDkim).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
            group.MapPost("/{id:guid}/dkim/{keyId:guid}/revoke", RevokeDkim).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        }
        group.MapPost("", Register).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/{id:guid}/verify", Verify).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/{id:guid}/diagnostics", Diagnose).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/{id:guid}/enabled", SetEnabled).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/{id:guid}/release", Release).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
    }

    private static MembershipActor Actor(HttpContext http) => new(
        Guid.Parse(http.User.FindFirstValue(AdminAuthentication.TenantClaim)!),
        Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!),
        long.Parse(http.User.FindFirstValue(AdminAuthentication.VersionClaim)!, CultureInfo.InvariantCulture));

    private static async Task<IResult> List(Guid? after, int? limit, HttpContext http, DomainRegistrationService service, CancellationToken ct)
    {
        var count = limit ?? 50;
        if (count is < 1 or > 100) return Results.BadRequest();
        return Results.Ok(await service.ListAsync(Actor(http).TenantId, after, count, ct));
    }

    private static async Task<IResult> Register(RegisterRequest request, HttpContext http, DomainRegistrationService service, CancellationToken ct) =>
        Result(await service.RegisterAsync(Actor(http), request.Name, ct), StatusCodes.Status201Created);

    private static async Task<IResult> Verify(Guid id, HttpContext http, DomainRegistrationService service, CancellationToken ct)
    {
        var result = await service.VerifyAsync(Actor(http), id, ct);
        if (result.Status == DomainStatus.Throttled)
        {
            http.Response.Headers.RetryAfter = "60";
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }
        return Result(result, StatusCodes.Status200OK);
    }

    private static async Task<IResult> ListDkim(Guid id, HttpContext http, DkimKeyService service, CancellationToken ct)
    {
        var result = await service.ListAsync(Actor(http), id, ct);
        return result.Status == DomainStatus.Success ? Results.Ok(result.Keys) : LifecycleResult(result.Status);
    }

    private static async Task<IResult> CreateDkim(Guid id, HttpContext http, DkimKeyService service, CancellationToken ct)
    {
        var result = await service.CreateAsync(Actor(http), id, ct);
        if (result.Status == DomainStatus.Throttled)
        {
            http.Response.Headers.RetryAfter = "60";
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }
        return result.Status == DomainStatus.Success ? Results.Json(result.Key, statusCode: StatusCodes.Status201Created) : LifecycleResult(result.Status);
    }

    private static async Task<IResult> VerifyDkim(Guid id, Guid keyId, HttpContext http, DkimKeyService service, CancellationToken ct)
    {
        var result = await service.VerifyPublicationAsync(Actor(http), id, keyId, ct);
        if (result.Status == DomainStatus.Throttled)
        {
            http.Response.Headers.RetryAfter = "60";
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }
        return result.Status switch
        {
            DomainStatus.Success => Results.Ok(result.Key),
            DomainStatus.ProofMissing => Results.UnprocessableEntity(),
            DomainStatus.DnsUnavailable => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
            _ => LifecycleResult(result.Status)
        };
    }

    private static async Task<IResult> ActivateDkim(Guid id, Guid keyId, ActivateDkimRequest request, HttpContext http, DkimKeyService service, CancellationToken ct) =>
        LifecycleResult(await service.ActivateAsync(Actor(http), id, keyId, request.ExpectedActiveKeyId, ct));

    private static async Task<IResult> RevokeDkim(Guid id, Guid keyId, HttpContext http, DkimKeyService service, CancellationToken ct) =>
        LifecycleResult(await service.RevokeAsync(Actor(http), id, keyId, ct));

    private static async Task<IResult> Diagnose(Guid id, HttpContext http, DomainRegistrationService service, CancellationToken ct)
    {
        var result = await service.DiagnoseAsync(Actor(http), id, ct);
        if (result.Status == DomainStatus.Throttled)
        {
            http.Response.Headers.RetryAfter = "60";
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }
        return result.Status == DomainStatus.Success ? Results.Ok(result.Diagnostics) : LifecycleResult(result.Status);
    }

    private static async Task<IResult> SetEnabled(Guid id, EnabledRequest request, HttpContext http, DomainRegistrationService service, CancellationToken ct) =>
        request.Enabled is bool enabled ? LifecycleResult(await service.SetEnabledAsync(Actor(http), id, enabled, ct)) : Results.BadRequest();

    private static async Task<IResult> Release(Guid id, HttpContext http, DomainRegistrationService service, CancellationToken ct) =>
        LifecycleResult(await service.ReleaseAsync(Actor(http), id, ct));

    private static IResult LifecycleResult(DomainStatus status) => status switch
    {
        DomainStatus.Success => Results.NoContent(),
        DomainStatus.Forbidden => Results.Forbid(),
        DomainStatus.NotFound => Results.NotFound(),
        DomainStatus.Conflict => Results.Conflict(),
        _ => Results.BadRequest()
    };

    private static IResult Result(DomainResult result, int successCode) => result.Status switch
    {
        DomainStatus.Success => Results.Json(result.Domain, statusCode: successCode),
        DomainStatus.Forbidden => Results.Forbid(),
        DomainStatus.NotFound => Results.NotFound(),
        DomainStatus.Conflict => Results.Conflict(),
        DomainStatus.ProofMissing => Results.UnprocessableEntity(),
        DomainStatus.DnsUnavailable => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
        _ => Results.BadRequest()
    };

    public sealed record ActivateDkimRequest([property: JsonRequired] Guid? ExpectedActiveKeyId);
    public sealed record EnabledRequest(bool? Enabled);
    public sealed record RegisterRequest(string? Name);
}
