using Azure.Storage.Blobs;
using Microsoft.AspNetCore.DataProtection;
using Rystem.CommunicationServices.Infrastructures.Cloud;
using System.Text.RegularExpressions;

namespace Rystem.CommunicationServices.Applications.Administration;

/// <summary>Separate shared key-ring storage and wrapping key, using explicit Azure identities.</summary>
public static class AzureDataProtection
{
    public sealed record Settings(string ApplicationName,Uri Blob,Uri Key,Guid ClientId)
    {
        public override string ToString()=>"Data Protection configuration [redacted]";
    }

    private static bool Matches(string? value,string pattern)=>
        value is not null && Regex.IsMatch(value,pattern,RegexOptions.CultureInvariant);

    public static Settings Parse(IConfiguration config)
    {
        var application=config["DataProtection:ApplicationName"];
        var account=config["DataProtection:Azure:Account"];
        var container=config["DataProtection:Azure:Container"];
        var vault=config["DataProtection:Azure:VaultName"];
        var key=config["DataProtection:Azure:KeyName"];
        var version=config["DataProtection:Azure:KeyVersion"];
        if(!Matches(application,@"\A[a-zA-Z0-9][a-zA-Z0-9._-]{7,79}\z") ||
            !Matches(account,@"\A[a-z0-9]{3,24}\z") ||
            !Matches(container,@"\A[a-z0-9][a-z0-9-]{1,61}[a-z0-9]\z") || container!.Contains("--",StringComparison.Ordinal) ||
            !Matches(vault,@"\A[a-z][a-z0-9-]{1,22}[a-z0-9]\z") || vault!.Contains("--",StringComparison.Ordinal) ||
            !Matches(key,@"\A[A-Za-z0-9-]{1,127}\z") ||
            !Matches(version,@"\A[0-9a-f]{32}\z") ||
            !Guid.TryParseExact(config["DataProtection:Azure:ManagedIdentityClientId"],"D",out var id) || id==Guid.Empty ||
            config["DataProtection:Directory"] is not null || config["DataProtection:CertificatePath"] is not null ||
            config["DataProtection:CertificatePassword"] is not null ||
            (string.Equals(config["ArtifactStorage:Azure:Account"],account,StringComparison.OrdinalIgnoreCase) &&
             string.Equals(config["ArtifactStorage:Azure:Container"],container,StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Explicit separate Azure Data Protection configuration required.");

        // One fixed object per independently provisioned key-ring container.
        return new(application!,new Uri($"https://{account}.blob.core.windows.net/{container}/keys.xml"),
            new Uri($"https://{vault}.vault.azure.net/keys/{key}/{version}"),id);
    }

    public static void Configure(IServiceCollection services,IConfiguration config)
    {
        var settings=Parse(config);
        var credential=AzureIdentity.Read(config).Credential(settings.ClientId.ToString("D"));
        var options=new BlobClientOptions();
        options.Diagnostics.IsLoggingEnabled=false;
        options.Diagnostics.IsLoggingContentEnabled=false;
        options.Diagnostics.IsDistributedTracingEnabled=false;
        var blob=new BlobClient(settings.Blob,credential,options);
        services.AddDataProtection().SetApplicationName(settings.ApplicationName)
            .PersistKeysToAzureBlobStorage(blob)
            .ProtectKeysWithAzureKeyVault(settings.Key,credential);
    }
}
