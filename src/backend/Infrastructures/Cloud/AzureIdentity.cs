using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.Configuration;

namespace Rystem.CommunicationServices.Infrastructures.Cloud;

/// <summary>How this process proves to Azure which user-assigned identity it is: the identity endpoint of the machine
/// (ManagedIdentity, the default) or the service account token Kubernetes projects into the pod (WorkloadIdentity).
/// Chosen explicitly; never the ambient default chain.</summary>
public sealed record AzureIdentity(bool Workload, string? TenantId, string? TokenFile)
{
    private const string PublicCloud = "https://login.microsoftonline.com";

    public static AzureIdentity Managed { get; } = new(false, null, null);

    public static AzureIdentity Read(IConfiguration configuration)
    {
        switch (configuration["AzureIdentity:Mode"])
        {
            case null or "ManagedIdentity": return Managed;
            case "WorkloadIdentity": break;
            default: throw new InvalidOperationException("AzureIdentity:Mode is ManagedIdentity or WorkloadIdentity.");
        }
        // The workload identity webhook of the cluster injects the AZURE_* values into the pod.
        var tenant = configuration["AzureIdentity:TenantId"] ?? configuration["AZURE_TENANT_ID"];
        var file = configuration["AzureIdentity:FederatedTokenFile"] ?? configuration["AZURE_FEDERATED_TOKEN_FILE"];
        var authority = configuration["AZURE_AUTHORITY_HOST"];
        if (!Guid.TryParseExact(tenant, "D", out var id) || id == Guid.Empty || string.IsNullOrEmpty(file) ||
            !Path.IsPathFullyQualified(file) ||
            authority is { Length: > 0 } && !string.Equals(authority.TrimEnd('/'), PublicCloud, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "Workload identity needs the tenant ID and the token file of the pod, in the Azure public cloud.");
        return new(true, tenant, file);
    }

    /// <param name="clientId">Null is the system-assigned identity, which only a machine has.</param>
    public TokenCredential Credential(string? clientId, Action<TokenCredentialOptions>? configure = null)
    {
        if (!Workload)
        {
            var managed = new ManagedIdentityCredentialOptions(string.IsNullOrEmpty(clientId)
                ? ManagedIdentityId.SystemAssigned : ManagedIdentityId.FromUserAssignedClientId(clientId));
            configure?.Invoke(managed);
            return new ManagedIdentityCredential(managed);
        }
        if (string.IsNullOrWhiteSpace(clientId))
            throw new InvalidOperationException("Workload identity needs the client ID of a user-assigned identity.");
        var options = new WorkloadIdentityCredentialOptions
        {
            ClientId = clientId, TenantId = TenantId, TokenFilePath = TokenFile,
            AuthorityHost = AzureAuthorityHosts.AzurePublicCloud, DisableInstanceDiscovery = true
        };
        configure?.Invoke(options);
        return new WorkloadIdentityCredential(options);
    }
}
