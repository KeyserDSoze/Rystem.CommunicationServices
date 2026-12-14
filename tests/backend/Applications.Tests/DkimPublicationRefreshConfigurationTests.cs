using Microsoft.Extensions.Configuration;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Applications.Email;
using Xunit;

namespace Rystem.CommunicationServices.Applications.Tests;

public sealed class DkimPublicationRefreshConfigurationTests
{
    [Theory]
    [InlineData(null,false,false)]
    [InlineData(null,true,true)]
    [InlineData("false",true,false)]
    [InlineData("true",false,true)]
    public void PublicationRefreshIsIndependentOfPrivateKeyGeneration(string? refresh,bool generate,bool expected)
    {
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["EmailDns:RefreshDkim"]=refresh,
            ["EmailDkim:Enabled"]=generate.ToString()
        }).Build();
        Assert.Equal(expected,DnsRefreshHostedService.RefreshDkimPublication(config));
    }

    [Fact]
    public void StandaloneDnsWorkerCanRefreshPublicKeysWithoutPrivateKeyMode()
    {
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["HostRuntime:Profile"]="DnsRefresh",
            ["EmailDns:RefreshEnabled"]="true",
            ["EmailDns:RefreshDkim"]="true"
        }).Build();
        Assert.Equal(RuntimeProfile.DnsRefresh,RuntimeProfiles.Read(config,true));
        Assert.True(DnsRefreshHostedService.RefreshDkimPublication(config));
        Assert.False(config.GetValue<bool>("EmailDkim:Enabled"));
        config["EmailDkim:Enabled"]="true";
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true));
    }

    [Fact]
    public void OtherIsolatedProfilesRejectDkimRefreshFlag()
    {
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["HostRuntime:Profile"]="Administration",
            ["EmailDns:RefreshDkim"]="true"
        }).Build();
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true));
    }
}
