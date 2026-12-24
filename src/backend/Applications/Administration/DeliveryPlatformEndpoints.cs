using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Applications.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Applications.Administration;

/// <summary>Platform administration of delivery: what each organization may use, and the platform relay.</summary>
public static class DeliveryPlatformEndpoints
{
    public static void MapDeliveryPlatformEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/admin/email/delivery").RequireAuthorization(AdminEndpoints.PlatformPolicy);
        group.MapGet("/organizations/{id:guid}", ReadPolicy);
        group.MapPost("/organizations/{id:guid}", SavePolicy).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapGet("/platform-relay", ReadRelay);
        group.MapPost("/platform-relay", SaveRelay).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/platform-relay/test", TestRelay).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
    }

    private static async Task<IResult> ReadPolicy(Guid id, HttpContext http, TransportConfigurationService service,
        CancellationToken ct)
    {
        var (outcome, policy) = await service.ReadPolicyAsync(TransportEndpoints.Actor(http), id, ct);
        return outcome != TransportOutcome.Success ? TransportEndpoints.Failure(http, outcome) : Results.Ok(new
        {
            organizationId = id,
            allowed = TransportEndpoints.Allowed(policy!.Policy),
            selected = policy.Selected is { } kind ? TransportKinds.Name(kind) : null,
            revision = policy.Revision
        });
    }

    private static async Task<IResult> SavePolicy(Guid id, PolicyRequest request, HttpContext http,
        TransportConfigurationService service, CancellationToken ct)
    {
        var outcome = await service.SavePolicyAsync(TransportEndpoints.Actor(http), id, request.Allowed, request.ExpectedRevision, ct);
        return outcome == TransportOutcome.Success ? await ReadPolicy(id, http, service, ct) : TransportEndpoints.Failure(http, outcome);
    }

    private static async Task<IResult> ReadRelay(HttpContext http, TransportConfigurationService service, CancellationToken ct) =>
        await service.ReadPlatformRelayAsync(TransportEndpoints.Actor(http), ct) is not { } settings ? Results.Forbid() : Results.Ok(new
        {
            relay = TransportEndpoints.RelayView(settings.Relay),
            returnPathMode = TransportEndpoints.Name(settings.ReturnPathMode),
            revision = settings.Revision,
            // Without a relay saved here, the deployment's EmailSmtp settings are used.
            source = settings.Relay is null ? "deployment" : "portal"
        });

    private static async Task<IResult> SaveRelay(RelayRequest request, HttpContext http, TransportConfigurationService service,
        CancellationToken ct)
    {
        var outcome = await service.SavePlatformRelayAsync(TransportEndpoints.Actor(http),
            new(request.Host, request.Port, request.Tls, request.Username, request.Password), request.ReturnPathMode,
            request.ExpectedRevision, ct);
        return outcome == TransportOutcome.Success ? await ReadRelay(http, service, ct) : TransportEndpoints.Failure(http, outcome);
    }

    private static async Task<IResult> TestRelay(HttpContext http, TransportConfigurationService service, CancellationToken ct)
    {
        var (outcome, result) = await service.TestPlatformRelayAsync(TransportEndpoints.Actor(http), ct);
        return outcome == TransportOutcome.Success
            ? Results.Ok(new { result = TransportEndpoints.Name(result) })
            : TransportEndpoints.Failure(http, outcome);
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record PolicyRequest(string?[]? Allowed, long? ExpectedRevision);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record RelayRequest(string? Host, int? Port, string? Tls, string? Username, string? Password,
        string? ReturnPathMode, long? ExpectedRevision)
    {
        public override string ToString() => "RelayRequest [redacted]";
    }
}
