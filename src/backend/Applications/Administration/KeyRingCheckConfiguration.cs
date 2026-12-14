using System.Text.RegularExpressions;

namespace Rystem.CommunicationServices.Applications.Administration;

/// <summary>Acceptance-only ring naming and configuration, without connecting.</summary>
public static class KeyRingCheckConfiguration
{
    public static void Validate(IConfiguration config)
    {
        if(config["DataProtection:Mode"]!="AzureBlobKeyVault" ||
            config.GetSection("ConnectionStrings").GetChildren().Any() ||
            config.GetSection("DatabaseAuthentication:ManagedIdentityClientIds").GetChildren().Any() ||
            config["DatabaseAuthentication:Mode"] is not null ||
            config["ArtifactStorage:Mode"] is not (null or "Disabled"))
            throw new InvalidOperationException("Key-ring acceptance requires isolated Azure storage configuration.");
        var suffix=config["HostRuntime:AcceptanceRing"];
        if(suffix is null || !Regex.IsMatch(suffix,@"\A[a-z0-9][a-z0-9-]{1,28}[a-z0-9]\z") ||
            suffix.Contains("--",StringComparison.Ordinal) ||
            config["DataProtection:ApplicationName"]!=$"acceptance-{suffix}-ring" ||
            config["DataProtection:Azure:Container"]!=$"acceptance-{suffix}-keys" ||
            config["DataProtection:Azure:KeyName"]!=$"acceptance-{suffix}-wrap" ||
            config["DataProtection:Azure:KeyVersion"]==new string('0',32))
            throw new InvalidOperationException("Key-ring acceptance requires dedicated names and a pinned key version.");
        _=AzureDataProtection.Parse(config);
    }
}
