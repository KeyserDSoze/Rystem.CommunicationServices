using System.Globalization;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;

namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>The organization's unsubscribe list (002-FR-047).</summary>
public static class UnsubscribeAdminEndpoints
{
    public static void MapUnsubscribeAdminEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/admin/email/unsubscribes").RequireAuthorization(AdminEndpoints.ReadyPolicy);
        // Keeps address cursors out of URLs and access logs. Read-only, but still requires CSRF.
        group.MapPost("/list", List).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/remove", Remove).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
    }

    private static MembershipActor Actor(HttpContext http) => new(
        Guid.Parse(http.User.FindFirstValue(AdminAuthentication.TenantClaim)!),
        Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!),
        long.Parse(http.User.FindFirstValue(AdminAuthentication.VersionClaim)!, CultureInfo.InvariantCulture));

    private static async Task<IResult> List(ListRequest request, HttpContext http, IUnsubscribeListStore store,
        CancellationToken ct)
    {
        if (request.After is { } after && (after.SenderAddress is null || after.Address is null)) return Results.BadRequest();
        var limit = request.Limit ?? 50;
        var (status, entries) = await store.ListAsync(Actor(http), request.After?.SenderAddress, request.After?.Address,
            limit, ct);
        if (status != DomainStatus.Success) return Failure(status);
        var items = entries.Select(x => new EntryDto(x.SenderAddress, x.Address, x.CreatedAt)).ToArray();
        // An exactly full page can have an empty successor.
        return Results.Ok(new PageDto(items,
            items.Length == limit ? new Key(items[^1].SenderAddress, items[^1].Address) : null));
    }

    private static async Task<IResult> Remove(Key request, HttpContext http, IUnsubscribeListStore store, CancellationToken ct)
    {
        var status = await store.RemoveAsync(Actor(http), request.SenderAddress, request.Address, ct);
        return status == DomainStatus.Success ? Results.NoContent() : Failure(status);
    }

    private static IResult Failure(DomainStatus status) => status switch
    {
        DomainStatus.Forbidden => Results.Forbid(),
        DomainStatus.NotFound => AdminError.Result(StatusCodes.Status404NotFound, AdminError.NotFound),
        _ => Results.BadRequest()
    };

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record Key(string? SenderAddress, string? Address)
    {
        public override string ToString() => "Key [redacted]";
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record ListRequest(Key? After, int? Limit)
    {
        public override string ToString() => "ListRequest [redacted]";
    }

    public sealed record EntryDto(string SenderAddress, string Address, DateTimeOffset CreatedAt)
    {
        public override string ToString() => "EntryDto [redacted]";
    }

    public sealed record PageDto(IReadOnlyList<EntryDto> Entries, Key? NextAfter)
    {
        public override string ToString() => "PageDto [redacted]";
    }
}
