using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>What each sender domain of the organization needs before direct delivery accepts its mail (002-FR-040,
/// FR-041), and a check on demand.</summary>
public static class SenderReadinessEndpoints
{
    public static void MapSenderReadinessEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/admin/email/sender-readiness").RequireAuthorization(AdminEndpoints.ReadyPolicy);
        group.MapGet("", Read);
        group.MapPost("/{domainId:guid}/check", Check).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
    }

    private static async Task<IResult> Read(HttpContext http, ISenderReadinessStore store, CancellationToken ct)
    {
        var actor = TransportEndpoints.Actor(http);
        return await store.ReadDirectDnsAsync(actor, ct) is { } platform && await store.ListAsync(actor, ct) is { } domains
            ? Results.Ok(View(platform, domains)) : Results.Forbid();
    }

    private static async Task<IResult> Check(Guid domainId, HttpContext http, ISenderReadinessStore store,
        SenderReadinessService readiness, CancellationToken ct)
    {
        var actor = TransportEndpoints.Actor(http);
        if (await store.ReadDirectDnsAsync(actor, ct) is not { } platform || await store.ListAsync(actor, ct) is not { } domains)
            return Results.Forbid();
        var missing = AdminError.Result(StatusCodes.Status404NotFound, AdminError.NotFound);
        if (domains.FirstOrDefault(x => x.DomainId == domainId) is not { } domain) return missing;
        var result = await readiness.CheckAsync(domain.Domain, platform, ct);
        return await store.SaveAsync(actor, domainId, result, ct) ? await Read(http, store, ct) : missing;
    }

    private static object View(DirectDns platform, IReadOnlyList<SenderReadiness> domains) => new
    {
        bounceHost = platform.BounceHost,
        spfInclude = platform.SpfInclude,
        returnPathLabel = platform.ReturnPathLabel,
        domains = domains.Select(domain => new
        {
            domainId = domain.DomainId,
            domain = domain.Domain,
            ready = domain.Ready,
            missing = domain.Missing,
            checkedAt = domain.CheckedAt,
            records = SenderDnsRequirements
                .ForDirect(domain.Domain, platform.ReturnPathLabel, platform.BounceHost, platform.SpfInclude)
                .Select(DesiredDnsRecords.ForSending)
                .Select(x => new { id = x.Id, name = x.Name, type = x.Type.ToString().ToUpperInvariant(), value = x.Value })
        })
    };
}
