using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Business.Mail.Dns;

public sealed record DnsConnectionRequest(DnsProviderKind Provider, DnsCredentialKind Credential, string? ZoneResource,
    IReadOnlyList<DnsRecordType> Types, string? ConsentVersion, bool Accepted, Guid? DirectoryId, Guid? ApplicationId,
    DnsCredentialInput Input)
{
    public override string ToString() => "DnsConnectionRequest [redacted]";
}

public enum DnsConnectionOutcome
{
    Success, Disabled, Forbidden, NotFound, Throttled, Invalid, ConsentRequired, ZoneUnrelated, ZoneNotAssigned,
    AlreadyExists, Conflict, AccountWideCredential
}

public sealed record DnsConnectionResult(DnsConnectionOutcome Outcome, DnsConnection? Connection = null);

/// <summary>Consent, custody and the access check of provider connections (005-US-02).</summary>
public sealed class DnsConnectionService(IDnsConnectionStore store, IDnsZoneProviderFactory factory, DnsZoneOpener opener,
    DnsProvisioningSettings settings, TimeProvider clock)
{
    /// <summary>Changes whenever what the administrator agrees to changes.</summary>
    public const string ConsentVersion = "dns-consent-v2";
    private static readonly DnsRecordType[] Writable = [DnsRecordType.Txt, DnsRecordType.Mx, DnsRecordType.Srv];

    public bool ServicePrincipalAvailable => Available(DnsProviderKind.AzureDns);

    /// <summary>The provider is switched on and a credential for it can be kept.</summary>
    public bool Available(DnsProviderKind provider) => settings.Enabled(provider) && opener.Protects;

    public Task<(DomainStatus Status, IReadOnlyList<DnsConnection>? Connections)> ListAsync(MembershipActor actor,
        CancellationToken ct) => store.ListAsync(actor, ct);

    public async Task<DnsConnectionResult> CreateAsync(MembershipActor actor, DnsConnectionRequest request, CancellationToken ct)
    {
        if (!settings.Enabled(request.Provider)) return new(DnsConnectionOutcome.Disabled);
        if (!Accepts(request.Provider, request.Credential) || factory.Parse(request.Provider, request.ZoneResource) is not { } zone ||
            request.Types.Count == 0 || request.Types.Distinct().Count() != request.Types.Count || request.Types.Except(Writable).Any())
            return new(DnsConnectionOutcome.Invalid);
        var servicePrincipal = request.Credential == DnsCredentialKind.ServicePrincipal;
        if (servicePrincipal ? request.DirectoryId is null || request.DirectoryId == Guid.Empty || request.ApplicationId is null ||
                request.ApplicationId == Guid.Empty
            : request.DirectoryId is not null || request.ApplicationId is not null)
            return new(DnsConnectionOutcome.Invalid);
        var sealedCredential = factory.Seal(request.Provider, request.Credential, request.Input);
        if (sealedCredential.Check != DnsCredentialCheck.Ok) return new(Outcome(sealedCredential.Check));
        if (request.Credential == DnsCredentialKind.ManagedIdentity ? !settings.ManagedIdentity : !opener.Protects)
            return new(DnsConnectionOutcome.Disabled);
        if (!request.Accepted || request.ConsentVersion != ConsentVersion) return new(DnsConnectionOutcome.ConsentRequired);

        var (status, domains) = await store.BeginAsync(actor, 1, ct);
        if (domains is null) return new(Outcome(status));
        if (!domains.Any(x => x == zone.ZoneName || x.EndsWith("." + zone.ZoneName, StringComparison.Ordinal)))
            return new(DnsConnectionOutcome.ZoneUnrelated);
        var now = clock.GetUtcNow();
        var connection = new DnsConnection(actor.TenantId, Guid.NewGuid(), request.Provider, request.Credential, zone.Resource,
            zone.ZoneName, Writable.Where(request.Types.Contains).ToArray(), request.DirectoryId, request.ApplicationId,
            DnsConnectionStatus.CheckFailed, null, now, now, null);
        var secret = sealedCredential.Secret is { } clear ? opener.Protect(connection, clear) : null;
        var (access, provider) = await opener.OpenAsync(connection, secret, ct);
        if (provider is null) return new(Outcome(access));
        using (provider)
        {
            var check = (await provider.CheckAccessAsync(ct)).Status;
            connection = connection with { Status = Status(check), LastCheck = check };
        }
        var saved = await store.CreateAsync(actor, new(connection, secret), ConsentVersion, ct);
        return saved switch
        {
            DomainStatus.Success => new(DnsConnectionOutcome.Success, connection),
            DomainStatus.Conflict => new(DnsConnectionOutcome.AlreadyExists),
            _ => new(Outcome(saved))
        };
    }

    public Task<DnsConnectionResult> CheckAsync(MembershipActor actor, Guid id, CancellationToken ct) =>
        CheckAsync(actor, id, null, ct);

    public Task<DnsConnectionResult> ReplaceSecretAsync(MembershipActor actor, Guid id, DnsCredentialInput input,
        CancellationToken ct) => CheckAsync(actor, id, input, ct);

    private async Task<DnsConnectionResult> CheckAsync(MembershipActor actor, Guid id, DnsCredentialInput? replacement,
        CancellationToken ct)
    {
        if (!settings.Any) return new(DnsConnectionOutcome.Disabled);
        var (status, stored) = await store.ReadAsync(actor, id, ct);
        if (stored is null) return new(Outcome(status));
        var connection = stored.Connection;
        if (!settings.Enabled(connection.Provider)) return new(DnsConnectionOutcome.Disabled);
        if (connection.Status == DnsConnectionStatus.Revoked) return new(DnsConnectionOutcome.Conflict);
        var secret = stored.Secret;
        if (replacement is not null)
        {
            if (connection.Credential == DnsCredentialKind.ManagedIdentity) return new(DnsConnectionOutcome.Invalid);
            var sealedCredential = factory.Seal(connection.Provider, connection.Credential, replacement);
            if (sealedCredential.Check != DnsCredentialCheck.Ok) return new(Outcome(sealedCredential.Check));
            if (!opener.Protects) return new(DnsConnectionOutcome.Disabled);
            secret = opener.Protect(connection, sealedCredential.Secret!);
        }
        (status, _) = await store.BeginAsync(actor, 1, ct);
        if (status != DomainStatus.Success) return new(Outcome(status));
        var (access, provider) = await opener.OpenAsync(connection, secret, ct);
        DnsProviderStatus check;
        if (provider is null)
        {
            if (access != DnsAccessStatus.SecretUnavailable) return new(Outcome(access));
            check = DnsProviderStatus.Unauthorized;
        }
        else
            using (provider) check = (await provider.CheckAccessAsync(ct)).Status;
        status = await store.SaveCheckAsync(actor, id, Status(check), check, replacement is null ? null : secret, ct);
        return status == DomainStatus.Success
            ? new(DnsConnectionOutcome.Success, connection with { Status = Status(check), LastCheck = check, CheckedAt = clock.GetUtcNow() })
            : new(Outcome(status));
    }

    public async Task<DnsConnectionResult> RevokeAsync(MembershipActor actor, Guid id, CancellationToken ct)
    {
        // Revoking works even with the integration switched off: it only removes access.
        var status = await store.RevokeAsync(actor, id, ct);
        return new(Outcome(status));
    }

    private static DnsConnectionStatus Status(DnsProviderStatus check) =>
        check == DnsProviderStatus.Success ? DnsConnectionStatus.Active : DnsConnectionStatus.CheckFailed;

    private static bool Accepts(DnsProviderKind provider, DnsCredentialKind credential) => provider switch
    {
        DnsProviderKind.AzureDns => credential is DnsCredentialKind.ManagedIdentity or DnsCredentialKind.ServicePrincipal,
        DnsProviderKind.Cloudflare => credential == DnsCredentialKind.ApiToken,
        DnsProviderKind.Route53 => credential == DnsCredentialKind.AccessKey,
        DnsProviderKind.GoogleCloudDns => credential == DnsCredentialKind.ServiceAccount,
        _ => false
    };

    private static DnsConnectionOutcome Outcome(DnsCredentialCheck check) => check == DnsCredentialCheck.AccountWide
        ? DnsConnectionOutcome.AccountWideCredential : DnsConnectionOutcome.Invalid;

    private static DnsConnectionOutcome Outcome(DomainStatus status) => status switch
    {
        DomainStatus.Success => DnsConnectionOutcome.Success,
        DomainStatus.Forbidden => DnsConnectionOutcome.Forbidden,
        DomainStatus.NotFound => DnsConnectionOutcome.NotFound,
        DomainStatus.Throttled => DnsConnectionOutcome.Throttled,
        DomainStatus.Conflict => DnsConnectionOutcome.Conflict,
        _ => DnsConnectionOutcome.Invalid
    };

    private static DnsConnectionOutcome Outcome(DnsAccessStatus status) => status switch
    {
        DnsAccessStatus.NotAssigned => DnsConnectionOutcome.ZoneNotAssigned,
        DnsAccessStatus.Disabled => DnsConnectionOutcome.Disabled,
        _ => DnsConnectionOutcome.Conflict
    };
}
