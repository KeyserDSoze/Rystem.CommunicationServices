using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Business.Mail.Dns;

public sealed record DnsZoneGrant(Guid Id, Guid OrganizationId, string OrganizationName, string ZoneResource, string ZoneName,
    DateTimeOffset CreatedAt, DateTimeOffset? RevokedAt);

public enum DnsGrantOutcome { Success, Disabled, Forbidden, NotFound, AlreadyAssigned, Invalid }

/// <summary>Every operation re-checks in the database that the actor is the platform administrator.</summary>
public interface IDnsZoneGrantStore
{
    Task<(DnsGrantOutcome Outcome, IReadOnlyList<DnsZoneGrant>? Grants)> ListAsync(MembershipActor actor, CancellationToken ct);
    Task<DnsGrantOutcome> CreateAsync(MembershipActor actor, Guid id, Guid organizationId, DnsZoneReference zone, CancellationToken ct);
    Task<DnsGrantOutcome> RevokeAsync(MembershipActor actor, Guid id, CancellationToken ct);
}

/// <summary>Assignment of zones to organizations for the platform's managed identity (005-FR-037).</summary>
public sealed class DnsZoneGrantService(IDnsZoneGrantStore store, IDnsZoneProviderFactory factory, DnsProvisioningSettings settings)
{
    public Task<(DnsGrantOutcome Outcome, IReadOnlyList<DnsZoneGrant>? Grants)> ListAsync(MembershipActor actor,
        CancellationToken ct) => store.ListAsync(actor, ct);

    public async Task<(DnsGrantOutcome Outcome, DnsZoneGrant? Grant)> CreateAsync(MembershipActor actor, Guid? organizationId,
        string? zoneResource, CancellationToken ct)
    {
        if (!settings.AzureDns || !settings.ManagedIdentity) return (DnsGrantOutcome.Disabled, null);
        if (organizationId is not { } organization || organization == Guid.Empty ||
            factory.Parse(DnsProviderKind.AzureDns, zoneResource) is not { } zone) return (DnsGrantOutcome.Invalid, null);
        var id = Guid.NewGuid();
        var outcome = await store.CreateAsync(actor, id, organization, zone, ct);
        if (outcome != DnsGrantOutcome.Success) return (outcome, null);
        var (listed, grants) = await store.ListAsync(actor, ct);
        return grants?.FirstOrDefault(x => x.Id == id) is { } grant ? (listed, grant) : (DnsGrantOutcome.NotFound, null);
    }

    // Revoking works with the integration switched off: it only removes access.
    public Task<DnsGrantOutcome> RevokeAsync(MembershipActor actor, Guid id, CancellationToken ct) =>
        store.RevokeAsync(actor, id, ct);
}
