using System.Globalization;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains;
using Rystem.CommunicationServices.Domains.Email;

namespace Rystem.CommunicationServices.Applications.Email;

public static class ApiKeyEndpoints
{
    public static void MapApiKeyEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/admin/email/api-keys").RequireAuthorization(AdminEndpoints.ReadyPolicy);
        group.MapGet("", List);
        group.MapPost("", Issue).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/{id:guid}/rotate", Rotate).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/{id:guid}/revoke", Revoke).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
    }

    private static MembershipActor Actor(HttpContext http) => new(
        Guid.Parse(http.User.FindFirstValue(AdminAuthentication.TenantClaim)!),
        Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!),
        long.Parse(http.User.FindFirstValue(AdminAuthentication.VersionClaim)!, CultureInfo.InvariantCulture));

    private static async Task<IResult> List(Guid? after, int? limit, Guid? serviceId, HttpContext http, IApiKeyStore store,
        CancellationToken ct)
    {
        if (after == Guid.Empty || limit is < 1 or > 100) return Results.BadRequest();
        var result = await store.ListAsync(Actor(http),after,limit ?? 50,ct,serviceId);
        return result.Status == DomainStatus.Success ? Results.Ok(result.Keys!.Select(PublicKey)) : Status(result.Status);
    }

    private static async Task<IResult> Issue(IssueRequest request, HttpContext http, IApiKeyStore store, CancellationToken ct)
    {
        if (request.LifetimeDays is not int days || days is < 1 or > 365 ||
            !SenderGroupName.IsValid(request.Name) || request.Grants is not { Length: >= 1 and <= ApiKeyGrants.Maximum })
            return Results.BadRequest();
        var grants = new List<SendGrant>(request.Grants.Length);
        foreach (var grant in request.Grants)
        {
            if (grant is null || grant.TargetId is not Guid id || id==Guid.Empty ||
                !string.Equals(grant.Action,"email.send",StringComparison.Ordinal)) return Results.BadRequest();
            var target = grant.Target switch { "sender" => GrantTarget.Sender, "group" => GrantTarget.Group, _ => (GrantTarget)0 };
            if (target == (GrantTarget)0) return Results.BadRequest();
            grants.Add(new("email.send",target,id));
        }
        if (!ApiKeyGrants.IsValid(grants)) return Results.BadRequest();
        return Disclose(await store.IssueAsync(Actor(http),request.Name,days,grants,ct));
    }

    private static async Task<IResult> Rotate(Guid id, RotateRequest request, HttpContext http, IApiKeyStore store, CancellationToken ct)
    {
        if (id==Guid.Empty || request.LifetimeDays is not int days || days is < 1 or > 365) return Results.BadRequest();
        return Disclose(await store.RotateAsync(Actor(http),id,days,ct));
    }

    private static async Task<IResult> Revoke(Guid id, HttpContext http, IApiKeyStore store, CancellationToken ct) =>
        id==Guid.Empty ? Results.BadRequest() : Status(await store.RevokeAsync(Actor(http),id,ct));

    private static IResult Disclose(ApiKeyIssueResult result)
    {
        if (result.Reason == DomainReason.LimitReached)
            return AdminError.Result(StatusCodes.Status409Conflict, AdminError.LimitReached);
        if (result.Reason == DomainReason.ServiceArchived)
            return AdminError.Result(StatusCodes.Status409Conflict, AdminError.ServiceArchived);
        if (result.Status != DomainStatus.Success) return Status(result.Status);
        if (result.Key is null || result.Credential is null || result.Credential.Id!=result.Key.Id)
            return Results.StatusCode(StatusCodes.Status500InternalServerError);
        var secret = result.Credential.RevealOnce();
        return secret is null ? Results.StatusCode(StatusCodes.Status500InternalServerError)
            : Results.Json(new IssuedKeyDto(PublicKey(result.Key),secret),statusCode:StatusCodes.Status201Created);
    }

    private static KeyDto PublicKey(StoredApiKey key) => new(key.Id,key.Name,key.CreatedAt,key.ExpiresAt,key.RevokedAt,key.ReplacedBy,
        key.Grants.Select(grant => new GrantDto(grant.Action,grant.Target switch
        {
            GrantTarget.Sender => "sender",
            GrantTarget.Group => "group",
            _ => throw new InvalidOperationException("Unknown stored grant kind.")
        },grant.TargetId)).ToArray(),key.ServiceId);

    private static IResult Status(DomainStatus status) => status switch
    {
        DomainStatus.Success => Results.NoContent(),
        DomainStatus.Forbidden => Results.Forbid(),
        DomainStatus.NotFound => Results.NotFound(),
        DomainStatus.Conflict => Results.Conflict(),
        _ => Results.BadRequest()
    };

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record GrantRequest(string? Action, string? Target, Guid? TargetId);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record IssueRequest(string? Name, int? LifetimeDays, GrantRequest?[]? Grants);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record RotateRequest(int? LifetimeDays);
    public sealed record GrantDto(string Action, string Target, Guid TargetId);
    public sealed record KeyDto(Guid Id,string Name,DateTimeOffset CreatedAt,DateTimeOffset ExpiresAt,
        DateTimeOffset? RevokedAt,Guid? ReplacedBy,IReadOnlyList<GrantDto> Grants,Guid ServiceId);
    public sealed record IssuedKeyDto(KeyDto Key,string Secret)
    {
        public override string ToString() => "IssuedKeyDto [redacted]";
    }
}
