using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;

namespace Rystem.CommunicationServices.Applications.Email;

public static class SenderEndpoints
{
    public static void MapSenderEndpoints(this WebApplication app)
    {
        var senders = app.MapGroup("/api/admin/email/senders").RequireAuthorization(AdminEndpoints.ReadyPolicy);
        senders.MapGet("", ListSenders);
        senders.MapPost("", CreateSender).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        senders.MapPost("/{id:guid}/enabled", EnableSender).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        senders.MapPost("/{id:guid}/display-name", RenameSender).AddEndpointFilter(AdminEndpoints.ValidateCsrf);

        var groups = app.MapGroup("/api/admin/email/sender-groups").RequireAuthorization(AdminEndpoints.ReadyPolicy);
        groups.MapGet("", ListGroups);
        groups.MapPost("", CreateGroup).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        groups.MapPost("/{id:guid}/enabled", EnableGroup).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        groups.MapPost("/{id:guid}/members/{senderId:guid}", SetMember).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
    }

    private static MembershipActor Actor(HttpContext http) => new(
        Guid.Parse(http.User.FindFirstValue(AdminAuthentication.TenantClaim)!),
        Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!),
        long.Parse(http.User.FindFirstValue(AdminAuthentication.VersionClaim)!, CultureInfo.InvariantCulture));

    private static async Task<IResult> ListSenders(Guid? after, int? limit, Guid? serviceId, HttpContext http, ISenderStore store,
        CancellationToken ct)
    {
        var result = await store.ListAsync(Actor(http), after, limit ?? 50, ct, serviceId);
        return result.Status == DomainStatus.Success ? Results.Ok(result.Senders!.Select(PublicSender)) : Status(result.Status);
    }

    private static async Task<IResult> CreateSender(CreateSenderRequest request, HttpContext http, ISenderStore store, CancellationToken ct)
    {
        if (request.DomainId is not Guid domainId || domainId == Guid.Empty) return Results.BadRequest();
        var result = await store.CreateAsync(Actor(http), domainId, request.Address, request.DisplayName, ct);
        return result.Reason switch
        {
            DomainReason.AddressInvalid => AdminError.Result(result.Status == DomainStatus.Invalid
                ? StatusCodes.Status400BadRequest : StatusCodes.Status409Conflict, AdminError.SenderAddressInvalid),
            DomainReason.NotVerified => AdminError.Result(StatusCodes.Status409Conflict, AdminError.DomainNotVerified),
            DomainReason.ServiceArchived => AdminError.Result(StatusCodes.Status409Conflict, AdminError.ServiceArchived),
            _ => SenderResponse(result, StatusCodes.Status201Created)
        };
    }

    private static async Task<IResult> EnableSender(Guid id, EnableSenderRequest request, HttpContext http, ISenderStore store, CancellationToken ct)
    {
        if (request.Enabled is not bool enabled) return Results.BadRequest();
        var result = await store.SetEnabledAsync(Actor(http), id, enabled, ct);
        // Only the domain's state stands in the way of enabling a sender.
        return result.Status == DomainStatus.Conflict
            ? AdminError.Result(StatusCodes.Status409Conflict, AdminError.DomainNotVerified)
            : SenderResponse(result, StatusCodes.Status200OK);
    }

    private static async Task<IResult> RenameSender(Guid id, RenameSenderRequest request, HttpContext http, ISenderStore store, CancellationToken ct)
    {
        if (request.ExpectedVersion is not long version || version < 0) return Results.BadRequest();
        // displayName must be present: null clears it, an omitted property is an incomplete request.
        string? name = null;
        if (request.DisplayName.ValueKind == JsonValueKind.String)
        {
            try { name = request.DisplayName.GetString(); }
            catch (InvalidOperationException) { return Results.BadRequest(); } // unpaired surrogate escape
        }
        else if (request.DisplayName.ValueKind != JsonValueKind.Null) return Results.BadRequest();
        var result = await store.SetDisplayNameAsync(Actor(http), id, version, name, ct);
        return result.Status == DomainStatus.Conflict
            ? AdminError.Result(StatusCodes.Status409Conflict, AdminError.VersionConflict)
            : SenderResponse(result, StatusCodes.Status200OK);
    }

    private static async Task<IResult> ListGroups(Guid? after, int? limit, Guid? serviceId, HttpContext http,
        ISenderGroupStore store, CancellationToken ct)
    {
        var result = await store.ListAsync(Actor(http), after, limit ?? 50, ct, serviceId);
        return result.Status == DomainStatus.Success ? Results.Ok(result.Groups!.Select(PublicGroup)) : Status(result.Status);
    }

    private static async Task<IResult> CreateGroup(CreateGroupRequest request, HttpContext http, ISenderGroupStore store, CancellationToken ct) =>
        GroupResponse(await store.CreateAsync(Actor(http), request.Name, ct, request.ServiceId), StatusCodes.Status201Created);

    private static async Task<IResult> EnableGroup(Guid id, EnableGroupRequest request, HttpContext http, ISenderGroupStore store, CancellationToken ct)
    {
        if (request.Enabled is not bool enabled || request.ExpectedVersion is not long version || version < 0)
            return Results.BadRequest();
        var result = await store.SetEnabledAsync(Actor(http), id, version, enabled, ct);
        return result.Status == DomainStatus.Conflict
            ? AdminError.Result(StatusCodes.Status409Conflict, AdminError.VersionConflict)
            : GroupResponse(result, StatusCodes.Status200OK);
    }

    private static async Task<IResult> SetMember(Guid id, Guid senderId, SetMemberRequest request, HttpContext http, ISenderGroupStore store, CancellationToken ct)
    {
        if (request.Included is not bool included || request.ExpectedVersion is not long version || version < 0)
            return Results.BadRequest();
        return GroupResponse(await store.SetMemberAsync(Actor(http), id, version, senderId, included, ct), StatusCodes.Status200OK);
    }

    private static SenderDto PublicSender(StoredSender sender) =>
        new(sender.Identity.Id, sender.Identity.DomainId, sender.Identity.Address, sender.Identity.Enabled, sender.Version,
            sender.DisplayName, sender.ProfileVersion, sender.ServiceId);

    private static GroupDto PublicGroup(StoredSenderGroup group) =>
        new(group.Id, group.Name, group.Enabled, group.Version, group.SenderIds, group.ServiceId);

    private static IResult SenderResponse(SenderResult result, int successCode) =>
        result.Status == DomainStatus.Success ? Results.Json(PublicSender(result.Sender!), statusCode: successCode) : Status(result.Status, result.Reason);

    private static IResult GroupResponse(SenderGroupResult result, int successCode) =>
        result.Status == DomainStatus.Success ? Results.Json(PublicGroup(result.Group!), statusCode: successCode) : Status(result.Status, result.Reason);

    private static IResult Status(DomainStatus status, DomainReason reason = DomainReason.None) => status switch
    {
        DomainStatus.Conflict when reason == DomainReason.LimitReached =>
            AdminError.Result(StatusCodes.Status409Conflict, AdminError.LimitReached),
        DomainStatus.Conflict when reason == DomainReason.AlreadyExists =>
            AdminError.Result(StatusCodes.Status409Conflict, AdminError.AlreadyExists),
        DomainStatus.Conflict when reason == DomainReason.VersionConflict =>
            AdminError.Result(StatusCodes.Status409Conflict, AdminError.VersionConflict),
        DomainStatus.Conflict when reason == DomainReason.ServiceArchived =>
            AdminError.Result(StatusCodes.Status409Conflict, AdminError.ServiceArchived),
        DomainStatus.Forbidden => Results.Forbid(),
        DomainStatus.NotFound => Results.NotFound(),
        DomainStatus.Conflict => Results.Conflict(),
        _ => Results.BadRequest()
    };

    public sealed record CreateSenderRequest(Guid? DomainId, string? Address, string? DisplayName);
    public sealed record RenameSenderRequest(JsonElement DisplayName, long? ExpectedVersion);
    public sealed record EnableSenderRequest(bool? Enabled);
    public sealed record CreateGroupRequest(string? Name, Guid? ServiceId = null);
    public sealed record EnableGroupRequest(bool? Enabled, long? ExpectedVersion);
    public sealed record SetMemberRequest(bool? Included, long? ExpectedVersion);
    public sealed record SenderDto(Guid Id, Guid DomainId, string Address, bool Enabled, long Version,
        string? DisplayName, long ProfileVersion, Guid ServiceId);
    public sealed record GroupDto(Guid Id, string Name, bool Enabled, long Version, IReadOnlyList<Guid> SenderIds, Guid ServiceId);
}
