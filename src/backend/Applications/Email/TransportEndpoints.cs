using System.Globalization;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;

namespace Rystem.CommunicationServices.Applications.Email;

/// <summary>How the organization delivers its mail. A saved password is never returned.</summary>
public static class TransportEndpoints
{
    public static void MapTransportEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/admin/email/transport").RequireAuthorization(AdminEndpoints.ReadyPolicy);
        group.MapGet("", Read);
        group.MapPost("", Save).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/test", Test).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
    }

    internal static MembershipActor Actor(HttpContext http) => new(
        Guid.Parse(http.User.FindFirstValue(AdminAuthentication.TenantClaim)!),
        Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!),
        long.Parse(http.User.FindFirstValue(AdminAuthentication.VersionClaim)!, CultureInfo.InvariantCulture));

    private static async Task<IResult> Read(HttpContext http, TransportConfigurationService service, CancellationToken ct) =>
        await service.ReadAsync(Actor(http), ct) is { } stored ? Results.Ok(View(stored)) : Results.Forbid();

    private static async Task<IResult> Save(SaveRequest request, HttpContext http, TransportConfigurationService service,
        CancellationToken ct)
    {
        var actor = Actor(http);
        var outcome = await service.SaveAsync(actor, new(request.Selected, request.Relay?.Input(), request.RetryWindowHours,
            request.ReturnPathMode, request.ExpectedRevision), ct);
        return outcome == TransportOutcome.Success ? await Read(http, service, ct) : Failure(http, outcome);
    }

    private static async Task<IResult> Test(HttpContext http, TransportConfigurationService service, CancellationToken ct)
    {
        var (outcome, result) = await service.TestAsync(Actor(http), ct);
        return outcome == TransportOutcome.Success ? Results.Ok(new { result = Name(result) }) : Failure(http, outcome);
    }

    private static object View(StoredTransport stored) => new
    {
        selected = stored.Selected is { } kind ? TransportKinds.Name(kind) : null,
        status = stored.Status switch
        {
            TransportSelectionStatus.Selected => "selected",
            TransportSelectionStatus.NotConfigured => "not_configured",
            TransportSelectionStatus.NotAllowed => "not_allowed",
            _ => "unavailable"
        },
        allowed = Allowed(stored.Policy),
        relay = RelayView(stored.Relay),
        returnPathMode = Name(stored.ReturnPathMode),
        retryWindowHours = stored.RetryWindowHours,
        revision = stored.Revision
    };

    internal static string[] Allowed(TransportPolicy policy) =>
        Enum.GetValues<TransportKind>().Where(policy.Allows).Select(TransportKinds.Name).ToArray();

    // A stored relay always has a password; only that fact is returned.
    internal static object? RelayView(StoredRelay? relay) => relay is null ? null : new
    {
        host = relay.Host,
        port = relay.Port,
        tls = relay.Tls == RelayTlsMode.StartTls ? "starttls" : "implicit",
        username = relay.Username,
        passwordSet = true
    };

    internal static string Name(ReturnPathMode mode) => mode == ReturnPathMode.Aligned ? "aligned" : "sender";

    internal static string Name(RelayTestResult result) => result switch
    {
        RelayTestResult.Ok => "ok",
        RelayTestResult.NotConfigured => "not_configured",
        RelayTestResult.DnsFailed => "dns_failed",
        RelayTestResult.AddressNotAllowed => "address_not_allowed",
        RelayTestResult.ConnectFailed => "connect_failed",
        RelayTestResult.TlsFailed => "tls_failed",
        RelayTestResult.AuthenticationFailed => "authentication_failed",
        RelayTestResult.Timeout => "timeout",
        _ => "failed"
    };

    internal static IResult Failure(HttpContext http, TransportOutcome outcome)
    {
        static IResult Bad(string code) => AdminError.Result(StatusCodes.Status400BadRequest, code);
        return outcome switch
        {
            TransportOutcome.Forbidden => Results.Forbid(),
            TransportOutcome.NotFound => Results.NotFound(),
            TransportOutcome.VersionConflict => AdminError.Result(StatusCodes.Status409Conflict, AdminError.VersionConflict),
            TransportOutcome.NotAllowed => AdminError.Result(StatusCodes.Status403Forbidden, AdminError.TransportNotAllowed),
            TransportOutcome.RelayRequired => Bad(AdminError.RelayRequired),
            TransportOutcome.PasswordRequired => Bad(AdminError.RelayPasswordRequired),
            TransportOutcome.HostInvalid => Bad(AdminError.RelayHostInvalid),
            TransportOutcome.AddressNotAllowed => Bad(AdminError.RelayAddressNotAllowed),
            TransportOutcome.PortNotAllowed => Bad(AdminError.RelayPortNotAllowed),
            TransportOutcome.ReturnPathUnavailable => Bad(AdminError.ReturnPathUnavailable),
            TransportOutcome.DirectUnavailable => Bad(AdminError.DirectUnavailable),
            TransportOutcome.FeatureDisabled => AdminError.Result(StatusCodes.Status409Conflict, AdminError.FeatureDisabled),
            TransportOutcome.Throttled => AdminError.TooManyRequests(http),
            _ => Bad(AdminError.InvalidRequest)
        };
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record RelayRequest(string? Host, int? Port, string? Tls, string? Username, string? Password)
    {
        internal RelayInput Input() => new(Host, Port, Tls, Username, Password);
        public override string ToString() => "RelayRequest [redacted]";
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record SaveRequest(string? Selected, RelayRequest? Relay, int? RetryWindowHours, string? ReturnPathMode,
        long? ExpectedRevision)
    {
        public override string ToString() => "SaveRequest [redacted]";
    }
}
