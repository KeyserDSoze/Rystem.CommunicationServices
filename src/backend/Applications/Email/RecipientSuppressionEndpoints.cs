using System.Globalization;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;

namespace Rystem.CommunicationServices.Applications.Email;

public static class RecipientSuppressionEndpoints
{
    public static void MapRecipientSuppressionEndpoints(this WebApplication app)
    {
        var group=app.MapGroup("/api/admin/email/suppressions").RequireAuthorization(AdminEndpoints.ReadyPolicy);
        group.MapPost("",Add).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        // Keep address cursors out of URLs/access logs. Read-only, but still requires CSRF.
        group.MapPost("/list",List).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/release",Release).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapGet("/hold",ReadHold);
        group.MapPost("/hold/reconcile",ReconcileHold).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
    }

    private static MembershipActor Actor(HttpContext http) => new(
        Guid.Parse(http.User.FindFirstValue(AdminAuthentication.TenantClaim)!),
        Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!),
        long.Parse(http.User.FindFirstValue(AdminAuthentication.VersionClaim)!,CultureInfo.InvariantCulture));

    private static async Task<IResult> Add(AddRequest request,HttpContext http,IRecipientSuppressionStore store,CancellationToken ct)
    {
        var status=await store.AddAsync(Actor(http),request.Address,ct);
        // Adding conflicts only when the tenant's list is full.
        return status==DomainStatus.Conflict ? AdminError.Result(StatusCodes.Status409Conflict,AdminError.LimitReached) : Status(status);
    }

    private static async Task<IResult> Release(ReleaseRequest request,HttpContext http,IRecipientSuppressionStore store,CancellationToken ct)
        => Status(await store.ReleaseAsync(Actor(http),request.Address,request.Revision??Guid.Empty,request.Reason,ct));

    private static async Task<IResult> List(ListRequest request,HttpContext http,IRecipientSuppressionStore store,CancellationToken ct)
    {
        if (request.Limit is <1 or >100) return Results.BadRequest();
        var limit=request.Limit??50;
        var result=await store.ListAsync(Actor(http),request.After,limit,ct);
        if (result.Status!=DomainStatus.Success) return Status(result.Status);
        var items=result.Entries!.Select(entry=>new EntryDto(entry.Address,entry.CreatedAt,
            entry.IsComplaint?"complaint":entry.IsHardBounce?"hard_bounce":"manual",entry.ActorId,entry.Revision,entry.CanRelease)).ToArray();
        // An exactly full page can have an empty successor. No extra unbounded count query.
        return Results.Ok(new PageDto(items,items.Length==limit?items[^1].Address:null));
    }

    private static async Task<IResult> ReadHold(HttpContext http,IRecipientSuppressionStore store,CancellationToken ct)
    {
        var result=await store.ReadHoldAsync(Actor(http),ct);
        return result.Status==DomainStatus.Success ? Results.Ok(new { held=result.Hold is not null,hold=result.Hold }) : Status(result.Status);
    }

    private static async Task<IResult> ReconcileHold(ReconcileRequest request,HttpContext http,IRecipientSuppressionStore store,CancellationToken ct)
    {
        var result=await store.ReconcileHoldAsync(Actor(http),request.Revision??Guid.Empty,ct);
        return result.Status==DomainStatus.Success
            ? Results.Ok(new { released=result.Released,moved=result.Moved,remaining=result.Remaining })
            : result.Status==DomainStatus.Conflict
                ? AdminError.Result(StatusCodes.Status409Conflict,AdminError.VersionConflict)
                : Status(result.Status);
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record ReconcileRequest(Guid? Revision);

    private static IResult Status(DomainStatus status) => status switch
    {
        DomainStatus.Success => Results.NoContent(),
        DomainStatus.Forbidden => Results.Forbid(),
        DomainStatus.Conflict => Results.Conflict(),
        _ => Results.BadRequest()
    };

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record AddRequest(string? Address)
    {
        public override string ToString() => "AddRequest [redacted]";
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record ListRequest(string? After,int? Limit)
    {
        public override string ToString() => "ListRequest [redacted]";
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record ReleaseRequest(string? Address,Guid? Revision,string? Reason)
    {
        public override string ToString() => "ReleaseRequest [redacted]";
    }

    public sealed record EntryDto(string Address,DateTimeOffset CreatedAt,string Source,Guid? ActorId,Guid Revision,bool CanRelease)
    {
        public override string ToString() => "EntryDto [redacted]";
    }

    public sealed record PageDto(IReadOnlyList<EntryDto> Entries,string? NextAfter)
    {
        public override string ToString() => "PageDto [redacted]";
    }
}
