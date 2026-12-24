using System.Security.Cryptography;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Dns;
using Rystem.CommunicationServices.Infrastructures.Dns.AzureDns;

namespace Rystem.CommunicationServices.Applications.Email;

public static class DnsProvisioningConfiguration
{
    public const string SpfInclude = "MailPlatform:SpfInclude";
    public const string Enabled = "EmailDns:Provisioning:Enabled";
    public const string AzureDnsEnabled = "EmailDns:Provisioning:AzureDns:Enabled";
    public const string ManagedIdentityClientId = "EmailDns:Provisioning:AzureDns:ManagedIdentityClientId";
    public const string WrappingKeyId = "EmailDns:Provisioning:WrappingKeyId";
    public const string WrappingKey = "EmailDns:Provisioning:WrappingKeyBase64";
    public const string CloudflareEnabled = "EmailDns:Provisioning:Cloudflare:Enabled";
    public const string Route53Enabled = "EmailDns:Provisioning:Route53:Enabled";
    public const string GoogleCloudDnsEnabled = "EmailDns:Provisioning:GoogleCloudDns:Enabled";
    public const string SimulatorUrl = "EmailDns:Provisioning:AzureDns:SimulatorUrl";

    /// <summary>Provider integrations are off unless both switches are on (005-FR-011).</summary>
    public static DnsProvisioningSettings Provisioning(IConfiguration configuration)
    {
        var identity = configuration[ManagedIdentityClientId];
        if (!string.IsNullOrEmpty(identity) && (!Guid.TryParseExact(identity, "D", out var id) || id == Guid.Empty))
            throw new InvalidOperationException($"{ManagedIdentityClientId} must be the client ID of a user-assigned identity.");
        bool On(string provider) => configuration.GetValue<bool>(Enabled) && configuration.GetValue<bool>(provider);
        return new(On(AzureDnsEnabled), !string.IsNullOrEmpty(identity), Simulator(configuration) is not null)
        {
            Cloudflare = On(CloudflareEnabled), Route53 = On(Route53Enabled), GoogleCloudDns = On(GoogleCloudDnsEnabled)
        };
    }

    /// <returns>Null when Azure itself is reached, which is the only choice of an ordinary build.</returns>
    public static Uri? Simulator(IConfiguration configuration)
    {
        var value = configuration[SimulatorUrl];
        if (string.IsNullOrEmpty(value)) return null;
#if RYSTEM_SIMULATED_PROVIDERS
        return Uri.TryCreate(value, UriKind.Absolute, out var address) && address.Scheme is "http" or "https" ? address
            : throw new InvalidOperationException($"{SimulatorUrl} must be an HTTP address.");
#else
        throw new InvalidOperationException($"{SimulatorUrl} is only for the local test stack; this build reaches Azure only.");
#endif
    }

    public static AzureDnsHttp AzureHttp(IConfiguration configuration)
    {
#if RYSTEM_SIMULATED_PROVIDERS
        if (Simulator(configuration) is { } address) return new(new SimulatedAzureDns(address), true);
#endif
        return new(DnsProviderTransport.Shared);
    }

    /// <summary>The simulator accepts any identity, so none is asked from Azure.</summary>
    public static Func<DnsZoneAccess, Azure.Core.TokenCredential>? Credentials(AzureDnsHttp http)
    {
#if RYSTEM_SIMULATED_PROVIDERS
        if (http.Simulated) return _ => new SimulatedAzureCredential();
#endif
        return null;
    }

    /// <returns>Null when no key is configured: service principal secrets can then be neither saved nor used.</returns>
    public static DnsCredentialProtector? CreateProtector(IConfiguration configuration)
    {
        var id = configuration[WrappingKeyId];
        var value = configuration[WrappingKey];
        if (string.IsNullOrEmpty(id) && string.IsNullOrEmpty(value)) return null;
        if (string.IsNullOrEmpty(id) || value is null || value.Length != 44)
            throw new InvalidOperationException("DNS provider credentials require both a 256-bit key and its identifier.");
        if (value == configuration["EmailDkim:WrappingKeyBase64"] || value == configuration[EmailDeliveryConfiguration.CredentialKey])
            throw new InvalidOperationException("The DNS credential key must differ from the DKIM and relay keys.");
        byte[]? key = null;
        try
        {
            key = Convert.FromBase64String(value);
            return new DnsCredentialProtector(id, key);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            throw new InvalidOperationException("Invalid DNS credential key configuration.");
        }
        finally { if (key is not null) CryptographicOperations.ZeroMemory(key); }
    }

    public static DnsRecordsSettings Create(IConfiguration configuration)
    {
        var value = configuration[SpfInclude];
        var include = string.IsNullOrWhiteSpace(value) ? null : SpfRecord.IncludeHost(value) ??
            throw new InvalidOperationException($"{SpfInclude} must be one host name, such as spf.example.net.");
        return new(new(include), configuration.GetValue<bool>("EmailDkim:Enabled"),
            configuration.GetValue<bool>("EmailDns:RequireAuthenticatedData"));
    }
}
