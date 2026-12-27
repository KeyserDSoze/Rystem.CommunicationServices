using System.Text.Json;
using System.Text.Json.Nodes;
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
        group.MapPost("/organizations/{id:guid}/pause", Pause).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapGet("/settings", ReadDirect);
        group.MapPost("/settings", SaveDirect).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/settings/enabled", EnableDirect).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/addresses", SaveAddress).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/preflight", RequestPreflight).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapGet("/unsubscribe", ReadUnsubscribe);
        group.MapPost("/unsubscribe", SaveUnsubscribe).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapGet("/feedback-providers", ReadFeedbackProviders);
        group.MapPost("/feedback-providers", SaveFeedbackProviders).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
    }

    private static async Task<IResult> ReadPolicy(Guid id, HttpContext http, TransportConfigurationService service,
        DirectPlatformService direct, CancellationToken ct)
    {
        var (outcome, policy) = await service.ReadPolicyAsync(TransportEndpoints.Actor(http), id, ct);
        if (outcome != TransportOutcome.Success) return TransportEndpoints.Failure(http, outcome);
        var (pause, paused) = await direct.PauseAsync(TransportEndpoints.Actor(http), id, null, ct);
        return pause != DirectOutcome.Success ? Failure(pause) : Results.Ok(new
        {
            organizationId = id,
            directPaused = paused,
            allowed = TransportEndpoints.Allowed(policy!.Policy),
            selected = policy.Selected is { } kind ? TransportKinds.Name(kind) : null,
            revision = policy.Revision
        });
    }

    private static async Task<IResult> SavePolicy(Guid id, PolicyRequest request, HttpContext http,
        TransportConfigurationService service, DirectPlatformService direct, CancellationToken ct)
    {
        var outcome = await service.SavePolicyAsync(TransportEndpoints.Actor(http), id, request.Allowed, request.ExpectedRevision, ct);
        return outcome == TransportOutcome.Success ? await ReadPolicy(id, http, service, direct, ct)
            : TransportEndpoints.Failure(http, outcome);
    }

    private static async Task<IResult> Pause(Guid id, PauseRequest request, HttpContext http,
        TransportConfigurationService service, DirectPlatformService direct, CancellationToken ct)
    {
        if (request.Paused is not { } paused) return Failure(DirectOutcome.Invalid);
        var (outcome, _) = await direct.PauseAsync(TransportEndpoints.Actor(http), id, paused, ct);
        return outcome == DirectOutcome.Success ? await ReadPolicy(id, http, service, direct, ct) : Failure(outcome);
    }

    private static async Task<IResult> ReadDirect(HttpContext http, DirectPlatformService direct, CancellationToken ct)
    {
        if (await direct.ReadAsync(TransportEndpoints.Actor(http), ct) is not { } stored) return Results.Forbid();
        var view = JsonNode.Parse(stored.GetRawText())!;
        // Stored by number; named for readers.
        foreach (var result in view["addresses"]!.AsArray().SelectMany(address => address!["checks"]!.AsArray())
            .SelectMany(checks => checks!["results"]?.AsArray() ?? []))
            result!["check"] = JsonNamingPolicy.SnakeCaseLower.ConvertName(((PreflightCheck)result["check"]!.GetValue<int>()).ToString());
        return Results.Ok(view);
    }

    private static async Task<IResult> SaveDirect(SettingsRequest request, HttpContext http, DirectPlatformService direct,
        CancellationToken ct)
    {
        var limits = request.Limits;
        var outcome = await direct.SaveSettingsAsync(TransportEndpoints.Actor(http), new(request.BounceHost, request.SpfInclude,
            request.ReturnPathLabel, request.ProbeDomains, request.Blocklists,
            limits is null ? null : new(limits.DestinationSessions, limits.DestinationPerMinute, limits.AddressSessions,
                limits.TenantConcurrent, limits.TenantPerMinute), request.WarmupCaps, request.ExpectedRevision), ct);
        return outcome == DirectOutcome.Success ? await ReadDirect(http, direct, ct) : Failure(outcome);
    }

    private static async Task<IResult> EnableDirect(EnableRequest request, HttpContext http, DirectPlatformService direct,
        CancellationToken ct)
    {
        var outcome = await direct.EnableAsync(TransportEndpoints.Actor(http), request.Enabled, request.ExpectedRevision, ct);
        return outcome == DirectOutcome.Success ? await ReadDirect(http, direct, ct) : Failure(outcome);
    }

    private static async Task<IResult> SaveAddress(AddressRequest request, HttpContext http, DirectPlatformService direct,
        CancellationToken ct)
    {
        var outcome = await direct.SaveAddressAsync(TransportEndpoints.Actor(http), new(request.Id, request.PublicAddress,
            request.LocalAddress, request.EhloName, request.Enabled, request.Paused, request.StaticConfirmed, request.Warmup,
            request.ExpectedRevision), ct);
        return outcome == DirectOutcome.Success ? await ReadDirect(http, direct, ct) : Failure(outcome);
    }

    private static async Task<IResult> RequestPreflight(HttpContext http, DirectPlatformService direct, CancellationToken ct)
    {
        var outcome = await direct.RequestPreflightAsync(TransportEndpoints.Actor(http), ct);
        return outcome == DirectOutcome.Success ? await ReadDirect(http, direct, ct) : Failure(outcome);
    }

    private static async Task<IResult> ReadUnsubscribe(HttpContext http, IUnsubscribeSettingsStore store, CancellationToken ct)
    {
        var (allowed, address) = await store.ReadAsync(TransportEndpoints.Actor(http), ct);
        return allowed ? Results.Ok(new { publicBaseUrl = address }) : Results.Forbid();
    }

    private static async Task<IResult> SaveUnsubscribe(UnsubscribeSettingsRequest request, HttpContext http,
        IUnsubscribeSettingsStore store, CancellationToken ct)
    {
        string? address = null;
        if (!string.IsNullOrWhiteSpace(request.PublicBaseUrl) &&
            (address = UnsubscribeRequest.NormalizeBaseUrl(request.PublicBaseUrl)) is null)
            return AdminError.Result(StatusCodes.Status400BadRequest, AdminError.InvalidRequest);
        return await store.SaveAsync(TransportEndpoints.Actor(http), address, ct)
            ? await ReadUnsubscribe(http, store, ct) : Results.Forbid();
    }

    private static async Task<IResult> ReadFeedbackProviders(HttpContext http, FeedbackProviderService service,
        CancellationToken ct) => await service.ReadAsync(TransportEndpoints.Actor(http), ct) is { } list
        ? Results.Ok(list) : Results.Forbid();

    private static async Task<IResult> SaveFeedbackProviders(FeedbackProvidersRequest request, HttpContext http,
        FeedbackProviderService service, CancellationToken ct)
    {
        var outcome = await service.SaveAsync(TransportEndpoints.Actor(http), request.Providers, request.Addresses,
            request.ExpectedVersion, ct);
        return outcome == DirectOutcome.Success ? await ReadFeedbackProviders(http, service, ct) : Failure(outcome);
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record FeedbackProvidersRequest(string?[]? Providers, string?[]? Addresses, long? ExpectedVersion);

    private static IResult Failure(DirectOutcome outcome) => outcome switch
    {
        DirectOutcome.Forbidden => Results.Forbid(),
        DirectOutcome.NotFound => AdminError.Result(StatusCodes.Status404NotFound, AdminError.NotFound),
        DirectOutcome.VersionConflict => AdminError.Result(StatusCodes.Status409Conflict, AdminError.VersionConflict),
        DirectOutcome.PreflightRequired => AdminError.Result(StatusCodes.Status409Conflict, AdminError.DirectPreflightRequired),
        _ => AdminError.Result(StatusCodes.Status400BadRequest, AdminError.InvalidRequest)
    };

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record UnsubscribeSettingsRequest(string? PublicBaseUrl);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record PauseRequest(bool? Paused);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record LimitsRequest(int? DestinationSessions, int? DestinationPerMinute, int? AddressSessions,
        int? TenantConcurrent, int? TenantPerMinute);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record SettingsRequest(string? BounceHost, string? SpfInclude, string? ReturnPathLabel,
        string?[]? ProbeDomains, string?[]? Blocklists, LimitsRequest? Limits, int[]? WarmupCaps, long? ExpectedRevision);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record EnableRequest(bool? Enabled, long? ExpectedRevision);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record AddressRequest(Guid? Id, string? PublicAddress, string? LocalAddress, string? EhloName, bool? Enabled,
        bool? Paused, bool? StaticConfirmed, bool? Warmup, long? ExpectedRevision);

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
