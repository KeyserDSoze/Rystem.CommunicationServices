using Microsoft.Extensions.Configuration;
using Rystem.CommunicationServices.Applications.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Applications.Tests;

public sealed class KeyRingCheckConfigurationTests
{
    private static IConfiguration Settings()=>new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string,string?>
        {
            ["HostRuntime:Profile"]="KeyRingCheck",
            ["HostRuntime:AcceptanceRing"]="lab",
            ["Administration:Enabled"]="false",
            ["DataProtection:Mode"]="AzureBlobKeyVault",
            ["DataProtection:ApplicationName"]="acceptance-lab-ring",
            ["DataProtection:Azure:Account"]="syntheticstorage",
            ["DataProtection:Azure:Container"]="acceptance-lab-keys",
            ["DataProtection:Azure:VaultName"]="synthetic-vault",
            ["DataProtection:Azure:KeyName"]="acceptance-lab-wrap",
            ["DataProtection:Azure:KeyVersion"]="aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            ["DataProtection:Azure:ManagedIdentityClientId"]="11111111-1111-4111-8111-111111111111"
        }).Build();

    [Fact]
    public void IsolatedRingAcceptedWithoutConnecting()
    {
        var config=Settings();
        Assert.Equal(RuntimeProfile.KeyRingCheck,RuntimeProfiles.Read(config,true));
        Assert.False(RuntimeProfiles.MapsAdministration(RuntimeProfile.KeyRingCheck));
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,false));
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true,true));
    }

    [Theory]
    [InlineData("Administration:Enabled","true")]
    [InlineData("EmailPublicApi:Enabled","true")]
    [InlineData("EmailOutbox:DispatchEnabled","true")]
    [InlineData("Telemetry:MetricsEnabled","true")]
    [InlineData("DataProtection:VerifyOnStartup","true")]
    [InlineData("HostRuntime:AcceptanceRing","lab--other")]
    [InlineData("DataProtection:Mode","FileCertificate")]
    [InlineData("DataProtection:ApplicationName","production-ring")]
    [InlineData("DataProtection:Azure:Container","production-keys")]
    [InlineData("DataProtection:Azure:KeyName","production-key")]
    [InlineData("DataProtection:Azure:KeyVersion","00000000000000000000000000000000")]
    [InlineData("ConnectionStrings:Postgres","synthetic")]
    [InlineData("DatabaseAuthentication:Mode","AzureManagedIdentity")]
    [InlineData("ArtifactStorage:Mode","AzureManagedIdentity")]
    [InlineData("KeyVaultSecrets:Mode","VersionPinned")]
    public void ConflictsRefused(string key,string value)
    {
        var config=Settings();
        config[key]=value;
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true));
    }
}
