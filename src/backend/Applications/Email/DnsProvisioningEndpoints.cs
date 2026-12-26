using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Applications.Email;

public static class DnsProvisioningEndpoints
{
    public static void MapDnsProvisioningEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/admin/email/domains").RequireAuthorization(AdminEndpoints.ReadyPolicy);
        group.MapGet("/{id:guid}/dns", Read);
        group.MapPost("/{id:guid}/dns/verify", Check).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/{id:guid}/dns/settings", SaveSettings).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/{id:guid}/dns/plans", Preview).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapPost("/{id:guid}/dns/plans/{planId:guid}/apply", Apply).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        group.MapGet("/{id:guid}/dns/operations", ListOperations);
        group.MapGet("/{id:guid}/dns/operations/{operationId:guid}", ReadOperation);
        group.MapPost("/{id:guid}/dns/operations/{operationId:guid}/rollback", Rollback).AddEndpointFilter(AdminEndpoints.ValidateCsrf);

        var connections = app.MapGroup("/api/admin/email/dns/connections").RequireAuthorization(AdminEndpoints.ReadyPolicy);
        connections.MapGet("", ListConnections);
        connections.MapPost("", CreateConnection).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        connections.MapPost("/{id:guid}/check", CheckConnection).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        connections.MapPost("/{id:guid}/credential", ReplaceCredential).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        connections.MapPost("/{id:guid}/revoke", RevokeConnection).AddEndpointFilter(AdminEndpoints.ValidateCsrf);

        var grants = app.MapGroup("/api/admin/platform/dns/zone-grants").RequireAuthorization(AdminEndpoints.PlatformPolicy);
        grants.MapGet("", ListGrants);
        grants.MapPost("", CreateGrant).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
        grants.MapPost("/{id:guid}/revoke", RevokeGrant).AddEndpointFilter(AdminEndpoints.ValidateCsrf);
    }

    private static async Task<IResult> ListGrants(HttpContext http, DnsZoneGrantService service, DnsProvisioningSettings settings,
        CancellationToken ct)
    {
        var (outcome, grants) = await service.ListAsync(Actor(http), ct);
        return outcome != DnsGrantOutcome.Success ? Results.Forbid() : Results.Ok(new
        {
            managedIdentity = settings.AzureDns && settings.ManagedIdentity,
            simulated = settings.Simulated,
            grants = grants!.Select(Body)
        });
    }

    private static async Task<IResult> CreateGrant(GrantRequest request, HttpContext http, DnsZoneGrantService service, CancellationToken ct)
    {
        var (outcome, grant) = await service.CreateAsync(Actor(http), request.OrganizationId, request.ZoneResourceId, ct);
        return outcome == DnsGrantOutcome.Success ? Results.Json(Body(grant!), statusCode: StatusCodes.Status201Created) : Refusal(outcome);
    }

    private static async Task<IResult> RevokeGrant(Guid id, HttpContext http, DnsZoneGrantService service, CancellationToken ct)
    {
        var outcome = await service.RevokeAsync(Actor(http), id, ct);
        return outcome == DnsGrantOutcome.Success ? Results.NoContent() : Refusal(outcome);
    }

    private static IResult Refusal(DnsGrantOutcome outcome) => outcome switch
    {
        DnsGrantOutcome.Disabled => AdminError.Result(StatusCodes.Status404NotFound, AdminError.FeatureDisabled),
        DnsGrantOutcome.Forbidden => Results.Forbid(),
        DnsGrantOutcome.NotFound => Results.NotFound(),
        DnsGrantOutcome.AlreadyAssigned => AdminError.Result(StatusCodes.Status409Conflict, AdminError.AlreadyExists),
        _ => AdminError.Result(StatusCodes.Status400BadRequest, AdminError.InvalidRequest)
    };

    private static object Body(DnsZoneGrant grant) => new
    {
        id = grant.Id,
        organizationId = grant.OrganizationId,
        organizationName = grant.OrganizationName,
        zoneResourceId = grant.ZoneResource,
        zoneName = grant.ZoneName,
        createdAt = grant.CreatedAt,
        revokedAt = grant.RevokedAt
    };

    public sealed record GrantRequest(Guid? OrganizationId, string? ZoneResourceId);

    private static async Task<IResult> Preview(Guid id, PlanRequest request, HttpContext http, DnsPlanService service,
        CancellationToken ct) =>
        Planned(await service.PreviewAsync(Actor(http), id, request.ConnectionId, ct), http);

    private static async Task<IResult> Rollback(Guid id, Guid operationId, HttpContext http, DnsPlanService service,
        CancellationToken ct) => Planned(await service.PreviewRollbackAsync(Actor(http), id, operationId, ct), http);

    private static IResult Planned(DnsPlanResult result, HttpContext http)
    {
        if (result.Plan is not { } plan) return Refusal(result.Outcome, http);
        return Results.Json(new
        {
            id = plan.Id,
            connectionId = plan.ConnectionId,
            rollbackOf = plan.RollbackOf,
            expiresAt = plan.ExpiresAt,
            blocked = Code(plan.Blocked),
            changes = plan.Changes.Select(x => new
            {
                id = x.Id,
                purpose = Code(x.Purpose),
                name = x.Name,
                type = x.Type.ToString().ToUpperInvariant(),
                kind = Code(x.Kind),
                ttl = x.Ttl,
                add = x.Add,
                remove = x.Remove,
                current = x.Current,
                requiresApproval = x.RequiresApproval,
                reason = x.Reason == DnsRecordReason.None ? null : Code(x.Reason)
            })
        }, statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> Apply(Guid id, Guid planId, ApplyRequest request, HttpContext http, DnsPlanService service,
        CancellationToken ct)
    {
        if (request.ApprovedChangeIds is not { Length: <= 100 } approved)
            return AdminError.Result(StatusCodes.Status400BadRequest, AdminError.InvalidRequest);
        var result = await service.ApplyAsync(Actor(http), id, planId, approved, ct);
        return result.Operation is { } operation
            ? Results.Json(Body(operation), statusCode: result.Created ? StatusCodes.Status202Accepted : StatusCodes.Status200OK)
            : Refusal(result.Outcome, http);
    }

    private static async Task<IResult> ListOperations(Guid id, HttpContext http, DnsPlanService service, CancellationToken ct)
    {
        var (outcome, operations) = await service.ListAsync(Actor(http), id, ct);
        return operations is null ? Refusal(outcome, http) : Results.Ok(operations.Select(Body));
    }

    private static async Task<IResult> ReadOperation(Guid id, Guid operationId, HttpContext http, DnsPlanService service,
        CancellationToken ct)
    {
        var (outcome, operations) = await service.ListAsync(Actor(http), id, ct);
        if (operations is null) return Refusal(outcome, http);
        return operations.FirstOrDefault(x => x.Id == operationId) is { } operation ? Results.Ok(Body(operation)) : Results.NotFound();
    }

    private static IResult Refusal(DnsPlanOutcome outcome, HttpContext http) => outcome switch
    {
        DnsPlanOutcome.Disabled => AdminError.Result(StatusCodes.Status404NotFound, AdminError.FeatureDisabled),
        DnsPlanOutcome.Forbidden => Results.Forbid(),
        DnsPlanOutcome.NotFound => Results.NotFound(),
        DnsPlanOutcome.Throttled => AdminError.TooManyRequests(http),
        DnsPlanOutcome.ZoneUnrelated => AdminError.Result(StatusCodes.Status400BadRequest, AdminError.DnsZoneUnrelated),
        DnsPlanOutcome.ZoneNotAssigned => AdminError.Result(StatusCodes.Status403Forbidden, AdminError.DnsZoneNotAssigned),
        DnsPlanOutcome.DomainUnavailable => AdminError.Result(StatusCodes.Status409Conflict, AdminError.DomainUnavailable),
        DnsPlanOutcome.ConnectionUnusable => AdminError.Result(StatusCodes.Status409Conflict, AdminError.DnsConnectionUnusable),
        DnsPlanOutcome.ProviderUnavailable => AdminError.Result(StatusCodes.Status503ServiceUnavailable, AdminError.DnsProviderUnavailable),
        DnsPlanOutcome.Blocked => AdminError.Result(StatusCodes.Status409Conflict, AdminError.DnsApplyBlocked),
        DnsPlanOutcome.Expired => AdminError.Result(StatusCodes.Status409Conflict, AdminError.DnsPlanExpired),
        DnsPlanOutcome.NotReversible => AdminError.Result(StatusCodes.Status409Conflict, AdminError.DnsNotReversible),
        _ => AdminError.Result(StatusCodes.Status400BadRequest, AdminError.InvalidRequest)
    };

    private static object Body(DnsOperation operation) => new
    {
        id = operation.Id,
        planId = operation.PlanId,
        connectionId = operation.ConnectionId,
        rollbackOf = operation.RollbackOf,
        state = Code(operation.State),
        createdAt = operation.CreatedAt,
        completedAt = operation.CompletedAt,
        results = operation.Results.Select(x => new
        {
            changeId = x.ChangeId,
            name = x.Name,
            type = x.Type.ToString().ToUpperInvariant(),
            state = Code(x.State),
            added = x.Added,
            removed = x.Removed
        })
    };

    public sealed record PlanRequest(Guid ConnectionId);
    public sealed record ApplyRequest(Guid[]? ApprovedChangeIds);

    private static async Task<IResult> ListConnections(HttpContext http, DnsConnectionService service,
        DnsProvisioningSettings settings, CancellationToken ct)
    {
        var (status, connections) = await service.ListAsync(Actor(http), ct);
        return status != DomainStatus.Success ? Results.Forbid() : Results.Ok(new
        {
            azureDns = new
            {
                enabled = settings.AzureDns,
                managedIdentity = settings.AzureDns && settings.ManagedIdentity,
                servicePrincipal = service.ServicePrincipalAvailable
            },
            providers = new
            {
                cloudflare = service.Available(DnsProviderKind.Cloudflare),
                route53 = service.Available(DnsProviderKind.Route53),
                googleCloudDns = service.Available(DnsProviderKind.GoogleCloudDns)
            },
            simulated = settings.Simulated,
            consentVersion = DnsConnectionService.ConsentVersion,
            connections = connections!.Select(Body)
        });
    }

    private static async Task<IResult> CreateConnection(ConnectionRequest request, HttpContext http,
        DnsConnectionService service, CancellationToken ct)
    {
        var types = request.RecordTypes?.Select(x => x switch
        {
            "TXT" => DnsRecordType.Txt, "MX" => DnsRecordType.Mx, "SRV" => DnsRecordType.Srv, _ => (DnsRecordType?)null
        }).ToArray() ?? [];
        DnsCredentialKind? kind = request.Credential switch
        {
            "managed_identity" => DnsCredentialKind.ManagedIdentity,
            "service_principal" => DnsCredentialKind.ServicePrincipal,
            "api_token" => DnsCredentialKind.ApiToken,
            "access_key" => DnsCredentialKind.AccessKey,
            "service_account" => DnsCredentialKind.ServiceAccount,
            _ => null
        };
        DnsProviderKind? provider = request.Provider switch
        {
            "azure_dns" => DnsProviderKind.AzureDns,
            "cloudflare" => DnsProviderKind.Cloudflare,
            "route53" => DnsProviderKind.Route53,
            "google_cloud_dns" => DnsProviderKind.GoogleCloudDns,
            _ => null
        };
        if (provider is null || kind is null || types.Any(x => x is null))
            return AdminError.Result(StatusCodes.Status400BadRequest, AdminError.InvalidRequest);
        var result = await service.CreateAsync(Actor(http), new(provider.Value, kind.Value, request.ZoneResourceId,
            types.Select(x => x!.Value).ToArray(), request.ConsentVersion, request.Accepted, request.DirectoryId,
            request.ApplicationId, new(request.ClientSecret, request.ApiToken, request.AccessKeyId, request.SecretAccessKey,
                request.ServiceAccountKey)), ct);
        return result.Outcome == DnsConnectionOutcome.Success
            ? Results.Json(Body(result.Connection!), statusCode: StatusCodes.Status201Created) : Refusal(result.Outcome, http);
    }

    private static async Task<IResult> CheckConnection(Guid id, HttpContext http, DnsConnectionService service, CancellationToken ct) =>
        Answer(await service.CheckAsync(Actor(http), id, ct), http);

    private static async Task<IResult> ReplaceCredential(Guid id, CredentialRequest request, HttpContext http,
        DnsConnectionService service, CancellationToken ct) =>
        Answer(await service.ReplaceSecretAsync(Actor(http), id, new(request.ClientSecret, request.ApiToken, request.AccessKeyId,
            request.SecretAccessKey, request.ServiceAccountKey), ct), http);

    private static async Task<IResult> RevokeConnection(Guid id, HttpContext http, DnsConnectionService service, CancellationToken ct)
    {
        var result = await service.RevokeAsync(Actor(http), id, ct);
        return result.Outcome == DnsConnectionOutcome.Success ? Results.NoContent() : Refusal(result.Outcome, http);
    }

    private static IResult Answer(DnsConnectionResult result, HttpContext http) =>
        result.Outcome == DnsConnectionOutcome.Success ? Results.Ok(Body(result.Connection!)) : Refusal(result.Outcome, http);

    private static IResult Refusal(DnsConnectionOutcome outcome, HttpContext http) => outcome switch
    {
        DnsConnectionOutcome.Disabled => AdminError.Result(StatusCodes.Status404NotFound, AdminError.FeatureDisabled),
        DnsConnectionOutcome.Forbidden => Results.Forbid(),
        DnsConnectionOutcome.NotFound => Results.NotFound(),
        DnsConnectionOutcome.Throttled => AdminError.TooManyRequests(http),
        DnsConnectionOutcome.AccountWideCredential =>
            AdminError.Result(StatusCodes.Status400BadRequest, AdminError.DnsAccountCredential),
        DnsConnectionOutcome.ConsentRequired => AdminError.Result(StatusCodes.Status400BadRequest, AdminError.ConsentRequired),
        DnsConnectionOutcome.ZoneUnrelated => AdminError.Result(StatusCodes.Status400BadRequest, AdminError.DnsZoneUnrelated),
        DnsConnectionOutcome.ZoneNotAssigned => AdminError.Result(StatusCodes.Status403Forbidden, AdminError.DnsZoneNotAssigned),
        DnsConnectionOutcome.AlreadyExists => AdminError.Result(StatusCodes.Status409Conflict, AdminError.AlreadyExists),
        DnsConnectionOutcome.Conflict => AdminError.Result(StatusCodes.Status409Conflict, AdminError.Conflict),
        _ => AdminError.Result(StatusCodes.Status400BadRequest, AdminError.InvalidRequest)
    };

    private static object Body(DnsConnection connection) => new
    {
        id = connection.Id,
        provider = Code(connection.Provider),
        credential = Code(connection.Credential),
        zoneResourceId = connection.ZoneResource,
        zoneName = connection.ZoneName,
        recordTypes = connection.Types.Select(x => x.ToString().ToUpperInvariant()),
        directoryId = connection.DirectoryId,
        applicationId = connection.ApplicationId,
        status = Code(connection.Status),
        lastCheck = Code(connection.LastCheck),
        checkedAt = connection.CheckedAt,
        createdAt = connection.CreatedAt,
        revokedAt = connection.RevokedAt
    };

    public sealed record ConnectionRequest(string? Provider, string? Credential, string? ZoneResourceId, string[]? RecordTypes,
        string? ConsentVersion, bool Accepted, Guid? DirectoryId, Guid? ApplicationId, string? ClientSecret, string? ApiToken,
        string? AccessKeyId, string? SecretAccessKey, string? ServiceAccountKey)
    {
        public override string ToString() => "ConnectionRequest [redacted]";
    }

    public sealed record CredentialRequest(string? ClientSecret, string? ApiToken, string? AccessKeyId, string? SecretAccessKey,
        string? ServiceAccountKey)
    {
        public override string ToString() => "CredentialRequest [redacted]";
    }

    private static MembershipActor Actor(HttpContext http) => new(
        Guid.Parse(http.User.FindFirstValue(AdminAuthentication.TenantClaim)!),
        Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!),
        long.Parse(http.User.FindFirstValue(AdminAuthentication.VersionClaim)!, CultureInfo.InvariantCulture));

    private static async Task<IResult> Read(Guid id, HttpContext http, DnsRecordsService service, IDnsDriftStore drift,
        DnsProvisioningSettings settings, CancellationToken ct) =>
        await ResultAsync(await service.ReadAsync(Actor(http), id, ct), http, drift, settings, ct);

    private static async Task<IResult> Check(Guid id, HttpContext http, DnsRecordsService service, IDnsDriftStore drift,
        DnsProvisioningSettings settings, CancellationToken ct) =>
        await ResultAsync(await service.CheckAsync(Actor(http), id, ct), http, drift, settings, ct);

    private static async Task<IResult> SaveSettings(Guid id, SettingsRequest request, HttpContext http,
        DnsRecordsService service, IDnsDriftStore drift, DnsProvisioningSettings settings, CancellationToken ct) =>
        await ResultAsync(await service.SaveSpfIncludeAsync(Actor(http), id, request.SpfInclude, ct), http, drift, settings, ct,
            AdminError.Conflict);

    // The records go with what the latest scheduled comparison found about those the platform published.
    private static async Task<IResult> ResultAsync(DnsRecordsResult result, HttpContext http, IDnsDriftStore drift,
        DnsProvisioningSettings settings, CancellationToken ct, string conflict = AdminError.VersionConflict)
    {
        switch (result.Status)
        {
            case DomainStatus.Success: break;
            case DomainStatus.Forbidden: return Results.Forbid();
            case DomainStatus.NotFound: return Results.NotFound();
            case DomainStatus.Throttled: return AdminError.TooManyRequests(http);
            case DomainStatus.Conflict: return AdminError.Result(StatusCodes.Status409Conflict, conflict);
            default: return AdminError.Result(StatusCodes.Status400BadRequest, AdminError.InvalidRequest);
        }
        var report = settings.Any ? (await drift.ReadDriftAsync(Actor(http), result.View!.Domain.Id, ct)).Report : null;
        return Results.Ok(Body(result.View!, report));
    }

    private static object Body(DomainDnsView view, DnsDriftReport? drift) => new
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
        checkedAt = view.CheckedAt,
        drift = drift is null ? null : new
        {
            checkedAt = drift.CheckedAt,
            failure = Code(drift.Failure),
            records = drift.Findings.Select(x => new
            {
                name = x.Name,
                type = x.Type.ToString().ToUpperInvariant(),
                state = Code(x.State),
                observed = x.Observed,
                since = x.Since,
                checkedAt = x.CheckedAt
            })
        }
    };

    // Codes are the enum names in snake case; the portal owns the wording.
    private static string? Code<T>(T? value) where T : struct, Enum =>
        value is { } present ? JsonNamingPolicy.SnakeCaseLower.ConvertName(present.ToString()) : null;

    private static string Code<T>(T value) where T : struct, Enum =>
        JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString());

    public sealed record SettingsRequest(string? SpfInclude);
}
