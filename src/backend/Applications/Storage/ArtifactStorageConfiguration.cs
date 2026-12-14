using Azure.Identity;
using Azure.Storage.Blobs;
using Rystem.CommunicationServices.Business.Storage;
using Rystem.CommunicationServices.Infrastructures.Storage;
using System.Text.RegularExpressions;

namespace Rystem.CommunicationServices.Applications.Storage;

/// <summary>Internal composition only; never creates containers or exposes artifacts to HTTP.</summary>
public static class ArtifactStorageConfiguration
{
    public static void AddArtifactStorage(this IServiceCollection services)
    {
        services.AddSingleton<IArtifactStore>(sp=>Create(sp.GetRequiredService<IConfiguration>()));
    }

    public static (Uri Container,Guid ClientId) ValidateAzure(IConfiguration config)
    {
        var account=config["ArtifactStorage:Azure:Account"];
        var container=config["ArtifactStorage:Azure:Container"];
        if(account is null || !Regex.IsMatch(account,@"\A[a-z0-9]{3,24}\z") ||
            container is null || !Regex.IsMatch(container,@"\A[a-z0-9][a-z0-9-]{1,61}[a-z0-9]\z") ||
            container.Contains("--",StringComparison.Ordinal) ||
            !Guid.TryParseExact(config["ArtifactStorage:Azure:ManagedIdentityClientId"],"D",out var clientId) ||
            clientId==Guid.Empty)
            throw new InvalidOperationException("Explicit Azure artifact storage configuration required.");
        return (new Uri($"https://{account}.blob.core.windows.net/{container}"),clientId);
    }

    public static IArtifactStore Create(IConfiguration config)
    {
        switch(config["ArtifactStorage:Mode"])
        {
            case "AzureManagedIdentity":
                var (container,clientId)=ValidateAzure(config);
                var credential=new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(clientId.ToString("D")));
                var options=new BlobClientOptions();
                options.Diagnostics.IsLoggingContentEnabled=false;
                options.Diagnostics.IsLoggingEnabled=false;
                options.Diagnostics.IsDistributedTracingEnabled=false;
                return new AzureBlobArtifactStore(new BlobContainerClient(container,credential,options));
            case "S3Compatible":
                return S3ArtifactStorageConfiguration.Create(config);
            case "Local":
                if(!OperatingSystem.IsLinux())
                    throw new InvalidOperationException("Local artifact storage requires Linux.");
                return new LocalArtifactStore(config["ArtifactStorage:Local:Directory"] ??
                    throw new InvalidOperationException("Explicit artifact directory required."));
            default:
                throw new InvalidOperationException("Artifact storage is not explicitly configured.");
        }
    }
}
