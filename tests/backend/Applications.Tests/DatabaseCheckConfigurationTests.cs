using Microsoft.Extensions.Configuration;
using Rystem.CommunicationServices.Applications.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Applications.Tests;

public sealed class DatabaseCheckConfigurationTests
{
    private static IConfiguration Settings()=>new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string,string?>
        {
            ["HostRuntime:Profile"]="DatabaseCheck",
            ["Administration:Enabled"]="false",
            ["DatabaseAuthentication:Mode"]="AzureManagedIdentity",
            ["ConnectionStrings:Postgres"]="Host=synthetic.postgres.database.azure.com;Database=rystem;Username=rystem_auth;Search Path=rystem;SSL Mode=VerifyFull",
            ["ConnectionStrings:PostgresTenant"]="Host=synthetic.postgres.database.azure.com;Database=rystem;Username=rystem_tenant;Search Path=rystem;SSL Mode=VerifyFull",
            ["DatabaseAuthentication:ManagedIdentityClientIds:Postgres"]="11111111-1111-4111-8111-111111111111",
            ["DatabaseAuthentication:ManagedIdentityClientIds:PostgresTenant"]="22222222-2222-4222-8222-222222222222"
        }).Build();

    [Fact]
    public void ExplicitDatabaseCheckRequiresProductionWithoutAdministration()
    {
        var config=Settings();
        Assert.Equal(RuntimeProfile.DatabaseCheck,RuntimeProfiles.Read(config,true));
        Assert.False(RuntimeProfiles.MapsAdministration(RuntimeProfile.DatabaseCheck));
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,false));
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true,true));
    }

    [Theory]
    [InlineData("Administration:Enabled","true")]
    [InlineData("EmailPublicApi:Enabled","true")]
    [InlineData("EmailOutbox:DispatchEnabled","true")]
    [InlineData("Telemetry:MetricsEnabled","true")]
    [InlineData("DataProtection:Mode","AzureBlobKeyVault")]
    [InlineData("KeyVaultSecrets:Mode","VersionPinned")]
    [InlineData("DatabaseAuthentication:Mode","Password")]
    [InlineData("ConnectionStrings:PostgresOutboxWorker","synthetic")]
    [InlineData("DatabaseAuthentication:ManagedIdentityClientIds:PostgresTenant","11111111-1111-4111-8111-111111111111")]
    [InlineData("ConnectionStrings:PostgresTenant","Host=other.postgres.database.azure.com;Database=rystem;Username=rystem_tenant;Search Path=rystem;SSL Mode=VerifyFull")]
    [InlineData("ConnectionStrings:PostgresTenant","Host=synthetic.postgres.database.azure.com;Database=rystem;Username=rystem_auth;Search Path=rystem;SSL Mode=VerifyFull")]
    [InlineData("ConnectionStrings:PostgresTenant","Host=synthetic.postgres.database.azure.com;Database=rystem;Username=rystem_tenant;Search Path=rystem;SSL Mode=Require")]
    public void ConflictingOrBroaderConfigurationRefused(string key,string value)
    {
        var config=Settings();
        config[key]=value;
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true));
    }
}
