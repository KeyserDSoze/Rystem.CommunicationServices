using Azure.Core;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Cloud;

namespace Rystem.CommunicationServices.Infrastructures.Dns.AzureDns;

public sealed class AzureDnsZoneProviderFactory(AzureDnsHttp http, string? managedIdentityClientId,
    Func<DnsZoneAccess, TokenCredential>? credentials = null, AzureIdentity? workload = null) : IDnsZoneProviderFactory
{
    private readonly Lazy<TokenCredential> identity = new(() =>
        AzureDnsCredentialFactory.ManagedIdentity(managedIdentityClientId!, http.Handler, workload));

    public DnsSealedCredential Seal(DnsProviderKind provider, DnsCredentialKind credential, DnsCredentialInput input)
    {
        if (input.ApiToken is not null || input.AccessKeyId is not null || input.SecretAccessKey is not null ||
            input.ServiceAccountKey is not null) return new(DnsCredentialCheck.Invalid);
        var secret = input.ClientSecret;
        if (credential == DnsCredentialKind.ManagedIdentity)
            return new(secret is null ? DnsCredentialCheck.Ok : DnsCredentialCheck.Invalid);
        return secret is { Length: > 0 and <= 512 } && secret.All(c => c is >= ' ' and <= '~') && secret.Trim() == secret
            ? new(DnsCredentialCheck.Ok, secret) : new(DnsCredentialCheck.Invalid);
    }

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
