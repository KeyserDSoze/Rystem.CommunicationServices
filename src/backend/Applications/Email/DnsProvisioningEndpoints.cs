using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Applications.Email;

public static class DnsProvisioningEndpoints
{
    public static void MapDnsProvisioningEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/admin/email/domains").RequireAuthorization(AdminEndpoints.ReadyPolicy);
        group.MapGet("/{id:guid}/dns", Read);
        group.MapPost("/{id:guid}/dns/verify", Check).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/{id:guid}/dns/settings", SaveSettings).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
    }

    private static MembershipActor Actor(HttpContext http) => new(
        Guid.Parse(http.User.FindFirstValue(AdminAuthentication.TenantClaim)!),
        Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!),
        long.Parse(http.User.FindFirstValue(AdminAuthentication.VersionClaim)!, CultureInfo.InvariantCulture));

    private static async Task<IResult> Read(Guid id, HttpContext http, DnsRecordsService service, CancellationToken ct) =>
        Result(await service.ReadAsync(Actor(http), id, ct), http);

    private static async Task<IResult> Check(Guid id, HttpContext http, DnsRecordsService service, CancellationToken ct) =>
        Result(await service.CheckAsync(Actor(http), id, ct), http);

    private static async Task<IResult> SaveSettings(Guid id, SettingsRequest request, HttpContext http,
        DnsRecordsService service, CancellationToken ct) =>
        Result(await service.SaveSpfIncludeAsync(Actor(http), id, request.SpfInclude, ct), http,
            AdminError.Conflict);

    private static IResult Result(DnsRecordsResult result, HttpContext http, string conflict = AdminError.VersionConflict) =>
        result.Status switch
        {
            DomainStatus.Success => Results.Ok(Body(result.View!)),
            DomainStatus.Forbidden => Results.Forbid(),
            DomainStatus.NotFound => Results.NotFound(),
            DomainStatus.Throttled => AdminError.TooManyRequests(http),
            DomainStatus.Conflict => AdminError.Result(StatusCodes.Status409Conflict, conflict),
            _ => AdminError.Result(StatusCodes.Status400BadRequest, AdminError.InvalidRequest)
        };

    private static object Body(DomainDnsView view) => new
    {
        domainId = view.Domain.Id,
        domain = view.Domain.Name,
        zone = view.Zone,
        claimed = view.Domain.Claimed,
        verified = view.Domain.Verified,
        enabled = view.Domain.Enabled,
        policyAllowed = view.Domain.PolicyAllowed,
        transport = view.Transport switch
        {
            TransportKind.PlatformRelay => "platform_relay",
            TransportKind.TenantRelay => "tenant_relay",
            TransportKind.Direct => "direct",
            _ => null
        },
        spfInclude = new
        {
            value = view.SpfInclude,
            source = Code(view.Source),
            editable = view.SpfIncludeEditable
        },
        dkim = Code(view.Dkim),
        records = view.Records.Select(x => new
        {
            id = x.Record.Id,
            purpose = Code(x.Record.Purpose),
            name = x.Record.Name,
            relativeName = x.RelativeName,
            type = x.Record.Type.ToString().ToUpperInvariant(),
            value = x.Record.Value,
            ttl = x.Record.Ttl,
            requirement = Code(x.Record.Requirement),
            key = x.Record.Key is { } key
                ? new { id = key.Id, status = key.State, publicationVerified = x.KeyPublicationVerified } : null,
            check = x.Check is { } check ? new
            {
                status = Code(check.State),
                reason = check.Reason == Domains.Mail.Dns.DnsRecordReason.None ? null : Code(check.Reason),
                observed = check.Observed,
                suggestedValue = check.Suggested
            } : null
        }),
        checkedAt = view.CheckedAt
    };

    // Codes are the enum names in snake case; the portal owns the wording.
    private static string? Code<T>(T? value) where T : struct, Enum =>
        value is { } present ? JsonNamingPolicy.SnakeCaseLower.ConvertName(present.ToString()) : null;

    private static string Code<T>(T value) where T : struct, Enum =>
        JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString());

    public sealed record SettingsRequest(string? SpfInclude);
}
