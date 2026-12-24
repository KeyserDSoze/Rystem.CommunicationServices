using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Identity;

namespace Rystem.CommunicationServices.Infrastructures.Dns.AzureDns;

/// <summary>The two credentials a connection may use. Never the ambient default chain (005-FR-009).</summary>
public static class AzureDnsCredentialFactory
{
    public static TokenCredential ManagedIdentity(string clientId, HttpMessageHandler transport)
    {
        if (string.IsNullOrWhiteSpace(clientId)) throw new ArgumentException("A managed identity client ID is required.");
        var options = new ManagedIdentityCredentialOptions(ManagedIdentityId.FromUserAssignedClientId(clientId))
            { Transport = Transport(transport) };
        options.Retry.MaxRetries = 1;
        options.Retry.NetworkTimeout = TimeSpan.FromSeconds(5);
        return new ManagedIdentityCredential(options);
    }

    public static TokenCredential ServicePrincipal(Guid directory, Guid application, string secret,
        HttpMessageHandler transport)
    {
        var options = new ClientSecretCredentialOptions
        {
            AuthorityHost = AzureAuthorityHosts.AzurePublicCloud,
            DisableInstanceDiscovery = true,
            Transport = Transport(transport)
        };
        options.Retry.MaxRetries = 1;
        options.Retry.NetworkTimeout = TimeSpan.FromSeconds(10);
        return new ClientSecretCredential(directory.ToString(), application.ToString(), secret, options);
    }

    private static HttpClientTransport Transport(HttpMessageHandler handler) =>
        new(new HttpClient(handler, disposeHandler: false));
}
