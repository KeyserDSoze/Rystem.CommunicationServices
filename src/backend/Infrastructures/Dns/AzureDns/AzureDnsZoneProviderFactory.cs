using Azure.Core;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;

namespace Rystem.CommunicationServices.Infrastructures.Dns.AzureDns;

public sealed class AzureDnsZoneProviderFactory(AzureDnsHttp http, string? managedIdentityClientId,
    Func<DnsZoneAccess, TokenCredential>? credentials = null) : IDnsZoneProviderFactory
{
    private readonly Lazy<TokenCredential> identity = new(() =>
        AzureDnsCredentialFactory.ManagedIdentity(managedIdentityClientId!, http.Handler));

    public DnsZoneReference? Parse(DnsProviderKind provider, string? resource) =>
        provider == DnsProviderKind.AzureDns && AzureDnsZoneId.Parse(resource) is { } zone
            ? new(zone.ToString(), zone.ZoneName) : null;

    public IDnsZoneProvider Bound(IDnsZoneProvider zone, IReadOnlyCollection<string> domains,
        IReadOnlyCollection<DnsRecordType> writable) => new BoundedDnsZoneProvider(zone, domains, writable);

    public IDnsZoneProvider Open(DnsZoneAccess access)
    {
        var zone = AzureDnsZoneId.Parse(access.ZoneResource) ?? throw new InvalidOperationException("Not an Azure DNS zone.");
        var credential = credentials?.Invoke(access) ?? (access.Credential == DnsCredentialKind.ManagedIdentity ? identity.Value
            : AzureDnsCredentialFactory.ServicePrincipal(access.DirectoryId!.Value, access.ApplicationId!.Value, access.Secret!,
                http.Handler));
        return new AzureDnsZoneProvider(zone, credential, http.Handler);
    }
}
