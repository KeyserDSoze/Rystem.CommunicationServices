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
        else
        {
            group.MapGet("/{id:guid}/dkim", DkimDisabled);
            group.MapPost("/{id:guid}/dkim", DkimDisabled).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
            group.MapPost("/{id:guid}/dkim/{keyId:guid}/verify", DkimDisabled).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
            group.MapPost("/{id:guid}/dkim/{keyId:guid}/activate", DkimDisabled).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
            group.MapPost("/{id:guid}/dkim/{keyId:guid}/revoke", DkimDisabled).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        }
        group.MapPost("", Register).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/{id:guid}/verify", Verify).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/{id:guid}/diagnostics", Diagnose).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/{id:guid}/enabled", SetEnabled).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/{id:guid}/release", Release).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
    }

    private static IResult DkimDisabled() => AdminError.Result(StatusCodes.Status404NotFound, AdminError.FeatureDisabled);

    private static MembershipActor Actor(HttpContext http) => new(
        Guid.Parse(http.User.FindFirstValue(AdminAuthentication.TenantClaim)!),
        Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!),
        long.Parse(http.User.FindFirstValue(AdminAuthentication.VersionClaim)!, CultureInfo.InvariantCulture));

    private static async Task<IResult> List(Guid? after, int? limit, Guid? serviceId, HttpContext http,
        DomainRegistrationService service, CancellationToken ct)
    {
        var count = limit ?? 50;
        if (count is < 1 or > 100) return Results.BadRequest();
        return Results.Ok(await service.ListAsync(Actor(http).TenantId, after, count, ct, serviceId));
    }

    private static async Task<IResult> Register(RegisterRequest request, HttpContext http, DomainRegistrationService service, CancellationToken ct)
    {
        var result = await service.RegisterAsync(Actor(http), request.Name, ct, request.ServiceId);
        return result.Status == DomainStatus.Invalid
            ? AdminError.Result(StatusCodes.Status400BadRequest, AdminError.DomainNotAllowed)
            : Result(result, StatusCodes.Status201Created);
    }

    private static async Task<IResult> Verify(Guid id, HttpContext http, DomainRegistrationService service, CancellationToken ct)
    {
        var result = await service.VerifyAsync(Actor(http), id, ct);
        if (result.Status == DomainStatus.Throttled) return AdminError.TooManyRequests(http);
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
        if (result.Status == DomainStatus.Throttled) return AdminError.TooManyRequests(http);
        return result.Status switch
        {
            DomainStatus.Success => Results.Json(result.Key, statusCode: StatusCodes.Status201Created),
            DomainStatus.Conflict when result.Reason == DomainReason.LimitReached =>
                AdminError.Result(StatusCodes.Status409Conflict, AdminError.LimitReached),
            DomainStatus.Conflict when result.Reason == DomainReason.NotVerified =>
                AdminError.Result(StatusCodes.Status409Conflict, AdminError.DomainNotVerified),
            _ => LifecycleResult(result.Status)
        };
    }

    private static async Task<IResult> VerifyDkim(Guid id, Guid keyId, HttpContext http, DkimKeyService service, CancellationToken ct)
    {
        var result = await service.VerifyPublicationAsync(Actor(http), id, keyId, ct);
        if (result.Status == DomainStatus.Throttled) return AdminError.TooManyRequests(http);
        return result.Status switch
        {
            DomainStatus.Success => Results.Ok(result.Key),
            DomainStatus.ProofMissing => AdminError.Result(StatusCodes.Status422UnprocessableEntity, AdminError.DnsRecordMissing),
            DomainStatus.DnsUnavailable => AdminError.Result(StatusCodes.Status503ServiceUnavailable, AdminError.DnsUnavailable),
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
        if (result.Status == DomainStatus.Throttled) return AdminError.TooManyRequests(http);
        return result.Status switch
        {
            DomainStatus.Success => Results.Ok(result.Diagnostics),
            DomainStatus.Conflict => AdminError.Result(StatusCodes.Status409Conflict, AdminError.DomainNotVerified),
            _ => LifecycleResult(result.Status)
        };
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
        DomainStatus.InUse => AdminError.Result(StatusCodes.Status409Conflict, AdminError.MailDomainInUse),
        _ => Results.BadRequest()
    };

    private static IResult Result(DomainResult result, int successCode) => result.Status switch
    {
        DomainStatus.Success => Results.Json(result.Domain, statusCode: successCode),
        DomainStatus.Forbidden => Results.Forbid(),
        DomainStatus.NotFound => Results.NotFound(),
        DomainStatus.Conflict => AdminError.Result(StatusCodes.Status409Conflict, result.Reason switch
        {
            DomainReason.LimitReached => AdminError.LimitReached,
            DomainReason.AlreadyExists => AdminError.AlreadyExists,
            DomainReason.VersionConflict => AdminError.VersionConflict,
            DomainReason.ServiceArchived => AdminError.ServiceArchived,
            // Disabled here, or claimed elsewhere: the answer does not say which.
            _ => AdminError.DomainUnavailable
        }),
        DomainStatus.ProofMissing => AdminError.Result(StatusCodes.Status422UnprocessableEntity, AdminError.DnsRecordMissing),
        DomainStatus.DnsUnavailable => AdminError.Result(StatusCodes.Status503ServiceUnavailable, AdminError.DnsUnavailable),
        _ => Results.BadRequest()
    };

    public sealed record ActivateDkimRequest([property: JsonRequired] Guid? ExpectedActiveKeyId);
    public sealed record EnabledRequest(bool? Enabled);
    public sealed record RegisterRequest(string? Name, Guid? ServiceId = null);
}
