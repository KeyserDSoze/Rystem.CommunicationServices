using System.Text.Json;
using System.Text.RegularExpressions;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Dns.AzureDns;
using Rystem.CommunicationServices.Infrastructures.Dns.Cloudflare;
using Rystem.CommunicationServices.Infrastructures.Dns.GoogleCloudDns;
using Rystem.CommunicationServices.Infrastructures.Dns.Route53;

namespace Rystem.CommunicationServices.Infrastructures.Dns;

/// <summary>The four providers. Azure brings its own transport and identities; the others share one.</summary>
public sealed partial class DnsZoneProviderFactory(AzureDnsZoneProviderFactory azure, DnsProviderHttp http) : IDnsZoneProviderFactory
{
    // Cloudflare's prefixed tokens, and the older ones of 40 characters.
    [GeneratedRegex(@"\A((cfut|cfat)_[A-Za-z0-9_-]{32,200}|[A-Za-z0-9_-]{40})\z")]
    private static partial Regex ApiToken();

    // The Global API Key opens the whole account: prefixed, or the older hexadecimal form.
    [GeneratedRegex(@"\A(cfk_[A-Za-z0-9_-]+|[0-9a-f]{37,45})\z")]
    private static partial Regex GlobalKey();

    // Long-term keys only: temporary ones also need a session token.
    [GeneratedRegex(@"\AAKIA[A-Z0-9]{16}\z")]
    private static partial Regex AccessKeyId();

    [GeneratedRegex(@"\A[A-Za-z0-9/+=]{40}\z")]
    private static partial Regex SecretAccessKey();

    private sealed record AwsKey(string AccessKeyId, string SecretAccessKey)
    {
        public override string ToString() => "AwsKey [redacted]";
    }

    public DnsSealedCredential Seal(DnsProviderKind provider, DnsCredentialKind credential, DnsCredentialInput input)
    {
        if (provider == DnsProviderKind.AzureDns) return azure.Seal(provider, credential, input);
        var invalid = new DnsSealedCredential(DnsCredentialCheck.Invalid);
        if (input.ClientSecret is not null) return invalid;
        switch (provider)
        {
            case DnsProviderKind.Cloudflare:
                if (input.AccessKeyId is not null || input.SecretAccessKey is not null || input.ServiceAccountKey is not null ||
                    input.ApiToken is not { } token) return invalid;
                if (GlobalKey().IsMatch(token)) return new(DnsCredentialCheck.AccountWide);
                return ApiToken().IsMatch(token) ? new(DnsCredentialCheck.Ok, token) : invalid;
            case DnsProviderKind.Route53:
                if (input.ApiToken is not null || input.ServiceAccountKey is not null || input.AccessKeyId is not { } id ||
                    input.SecretAccessKey is not { } key || !AccessKeyId().IsMatch(id) || !SecretAccessKey().IsMatch(key))
                    return invalid;
                return new(DnsCredentialCheck.Ok, JsonSerializer.Serialize(new AwsKey(id, key)));
            case DnsProviderKind.GoogleCloudDns:
                if (input.ApiToken is not null || input.AccessKeyId is not null || input.SecretAccessKey is not null) return invalid;
                return GoogleServiceAccount.FromKeyFile(input.ServiceAccountKey) is { } account
                    ? new(DnsCredentialCheck.Ok, account.ToSecret()) : invalid;
            default: return invalid;
        }
    }

    public DnsZoneReference? Parse(DnsProviderKind provider, string? resource) => provider switch
    {
        DnsProviderKind.AzureDns => azure.Parse(provider, resource),
        DnsProviderKind.Cloudflare => CloudflareZone.Parse(resource) is { } zone ? new(zone.ToString(), zone.ZoneName) : null,
        DnsProviderKind.Route53 => Route53Zone.Parse(resource) is { } zone ? new(zone.ToString(), zone.ZoneName) : null,
        DnsProviderKind.GoogleCloudDns => GoogleCloudDnsZone.Parse(resource) is { } zone
            ? new(zone.ToString(), zone.ZoneName) : null,
        _ => null
    };

    public IDnsZoneProvider Bound(IDnsZoneProvider zone, IReadOnlyCollection<string> domains,
        IReadOnlyCollection<DnsRecordType> writable) => new BoundedDnsZoneProvider(zone, domains, writable);

    public IDnsZoneProvider Open(DnsZoneAccess access)
    {
        switch (access.Provider)
        {
            case DnsProviderKind.AzureDns: return azure.Open(access);
            case DnsProviderKind.Cloudflare:
                return new CloudflareDnsZoneProvider(Zone(CloudflareZone.Parse(access.ZoneResource)), access.Secret!, http.Handler);
            case DnsProviderKind.Route53:
                var key = JsonSerializer.Deserialize<AwsKey>(access.Secret!)!;
                return new Route53DnsZoneProvider(Zone(Route53Zone.Parse(access.ZoneResource)), key.AccessKeyId,
                    key.SecretAccessKey, http.Handler);
            case DnsProviderKind.GoogleCloudDns:
                return new GoogleCloudDnsZoneProvider(Zone(GoogleCloudDnsZone.Parse(access.ZoneResource)),
                    GoogleServiceAccount.FromSecret(access.Secret!)!, http.Handler);
            default: throw new InvalidOperationException("Unknown DNS provider.");
        }
    }

    private static T Zone<T>(T? zone) where T : class => zone ?? throw new InvalidOperationException("Not a zone of this provider.");
}
