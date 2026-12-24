using System.Security.Cryptography;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Business.Mail.Dns;

/// <param name="AzureDns">Provisioning and the Azure DNS integration are both switched on. The same holds for the
/// other providers' properties.</param>
/// <param name="ManagedIdentity">The operator configured the platform's managed identity.</param>
/// <param name="Simulated">The provider is the local stack's stand-in, not Azure.</param>
public sealed record DnsProvisioningSettings(bool AzureDns, bool ManagedIdentity, bool Simulated = false)
{
    public bool Cloudflare { get; init; }
    public bool Route53 { get; init; }
    public bool GoogleCloudDns { get; init; }
    public bool Any => AzureDns || Cloudflare || Route53 || GoogleCloudDns;

    public bool Enabled(DnsProviderKind provider) => provider switch
    {
        DnsProviderKind.AzureDns => AzureDns,
        DnsProviderKind.Cloudflare => Cloudflare,
        DnsProviderKind.Route53 => Route53,
        DnsProviderKind.GoogleCloudDns => GoogleCloudDns,
        _ => false
    };
}

public enum DnsAccessStatus { Ok, Disabled, NotAssigned, SecretUnavailable }

/// <summary>Opens the zone of a connection, re-checking everything that allows it at this moment.</summary>
public sealed class DnsZoneOpener(IDnsZoneProviderFactory factory, IDnsZoneGrants grants, DnsProvisioningSettings settings,
    IDnsCredentialProtector? protector = null)
{
    public bool Protects => protector is not null;

    public async Task<(DnsAccessStatus Status, IDnsZoneProvider? Provider)> OpenAsync(DnsConnection connection,
        ProtectedCredential? secret, CancellationToken ct)
    {
        if (!settings.Enabled(connection.Provider)) return (DnsAccessStatus.Disabled, null);
        string? clear = null;
        if (connection.Credential == DnsCredentialKind.ManagedIdentity)
        {
            if (!settings.ManagedIdentity) return (DnsAccessStatus.Disabled, null);
            if (!await grants.IsAssignedAsync(connection.TenantId, connection.ZoneResource, ct))
                return (DnsAccessStatus.NotAssigned, null);
        }
        else
        {
            if (protector is null || secret is null) return (DnsAccessStatus.SecretUnavailable, null);
            try { clear = protector.Unprotect(Context(connection), secret); }
            // Saved with another key.
            catch (CryptographicException) { return (DnsAccessStatus.SecretUnavailable, null); }
        }
        return (DnsAccessStatus.Ok, factory.Open(new(connection.Provider, connection.Credential, connection.ZoneResource,
            connection.DirectoryId, connection.ApplicationId, clear)));
    }

    public IDnsZoneProvider Bound(IDnsZoneProvider zone, string domain, IReadOnlyCollection<DnsRecordType> writable) =>
        factory.Bound(zone, [domain], writable);

    public ProtectedCredential Protect(DnsConnection connection, string secret) =>
        (protector ?? throw new InvalidOperationException("No DNS credential key is configured.")).Protect(Context(connection), secret);

    private static DnsCredentialContext Context(DnsConnection connection) => new(connection.TenantId, connection.Id,
        connection.Provider, connection.ZoneResource, connection.DirectoryId ?? Guid.Empty, connection.ApplicationId ?? Guid.Empty);
}

/// <summary>An assignment a worker already learned from the database with what it claimed.</summary>
internal sealed class KnownZoneAssignment(bool assigned) : IDnsZoneGrants
{
    public Task<bool> IsAssignedAsync(Guid tenantId, string zoneResource, CancellationToken ct) => Task.FromResult(assigned);
}
