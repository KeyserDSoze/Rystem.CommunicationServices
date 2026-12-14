using Microsoft.Extensions.Configuration;
using Rystem.CommunicationServices.Applications.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Applications.Tests;

public sealed class RuntimeProfilesTests
{
    private static IConfiguration Config(string? profile=null)
    {
        var values=new Dictionary<string,string?> { ["HostRuntime:Profile"]=profile };
        if(profile=="EmailApi")
        {
            values["EmailPublicApi:Enabled"]="true";
            values["BackendTls:Mode"]="ExplicitPfx";
        }
        if(profile=="Dispatch")
        {
            values["EmailOutbox:DispatchEnabled"]="true";
            values["EmailDkim:Enabled"]="true";
        }
        if(profile=="DnsRefresh") values["EmailDns:RefreshEnabled"]="true";
        if(profile=="Retention") values["EmailOutbox:RetentionEnabled"]="true";
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [Theory]
    [InlineData("Administration",true)]
    [InlineData("EmailApi",false)]
    [InlineData("Dispatch",false)]
    [InlineData("DnsRefresh",false)]
    [InlineData("Retention",false)]
    public void IsolatedProfilesRequireExactFlags(string profile,bool admin)
    {
        var config=Config(profile);
        Assert.Equal(admin,RuntimeProfiles.MapsAdministration(RuntimeProfiles.Read(config,true)));
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,false));
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true,offline:true));
        config["EmailDsn:IntakeEnabled"]="true";
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true));
    }

    [Fact]
    public void NonadminRejectsKeyRingAndPlainHttpApi()
    {
        var config=Config("EmailApi");
        config["DataProtection:Mode"]="AzureBlobKeyVault";
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true));
        config["DataProtection:Mode"]=null;
        config["BackendTls:Mode"]="Default";
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true));
    }

    [Fact]
    public void ExistingCombinedBehaviorIsPreserved()
    {
        Assert.Equal(RuntimeProfile.Combined,RuntimeProfiles.Read(Config(),false,true));
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(Config("unknown"),true));
    }
}
