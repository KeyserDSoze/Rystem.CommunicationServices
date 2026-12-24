using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Business.Mail.Dns;

/// <param name="Resource">The canonical identifier of the zone at its provider.</param>
public sealed record DnsZoneReference(string Resource, string ZoneName);

/// <summary>What is needed to reach one zone. The secret is null for a managed identity.</summary>
public sealed record DnsZoneAccess(DnsProviderKind Provider, DnsCredentialKind Credential, string ZoneResource,
    Guid? DirectoryId, Guid? ApplicationId, string? Secret)
{
    public override string ToString() => "DnsZoneAccess [redacted]";
}

public interface IDnsZoneProviderFactory
{
    /// <returns>Null when the text is not the identifier of a zone of this provider.</returns>
    DnsZoneReference? Parse(DnsProviderKind provider, string? resource);
    /// <summary>The whole zone: callers bound it to the organization's domains before writing.</summary>
    IDnsZoneProvider Open(DnsZoneAccess access);
    /// <summary>Limits a zone to names at or below these domains and to these record types.</summary>
    IDnsZoneProvider Bound(IDnsZoneProvider zone, IReadOnlyCollection<string> domains, IReadOnlyCollection<DnsRecordType> writable);
}

/// <summary>Zones the platform administrator assigned to organizations for the platform's managed identity.</summary>
public interface IDnsZoneGrants
{
    Task<bool> IsAssignedAsync(Guid tenantId, string zoneResource, CancellationToken ct);
}
