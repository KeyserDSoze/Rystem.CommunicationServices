using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Rystem.CommunicationServices.Applications.Administration;
using System.Net;
using Xunit;

namespace Rystem.CommunicationServices.Applications.Tests;

public sealed class ProxyCheckConfigurationTests
{
    private static IConfiguration Settings()=>new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string,string?>
        {
            ["HostRuntime:Profile"]="ProxyCheck",
            ["Administration:Enabled"]="false",
            ["HostRuntime:ProxyHost"]="synthetic.azurewebsites.net",
            ["HostRuntime:ProxyPeers"]="10.1.2.3,172.16.0.4"
        }).Build();

    private static DefaultHttpContext Request(string peer="10.1.2.3",string host="synthetic.azurewebsites.net",string proto="https")
    {
        var http=new DefaultHttpContext();
        http.Connection.RemoteIpAddress=IPAddress.Parse(peer);
        http.Request.Host=new HostString(host);
        http.Request.Scheme="http";
        http.Request.Headers["X-Forwarded-Proto"]=proto;
        return http;
    }

    [Fact]
    public void IsolatedProfileNeverMapsAdministration()
    {
        var config=Settings();
        Assert.Equal(RuntimeProfile.ProxyCheck,RuntimeProfiles.Read(config,true));
        Assert.False(RuntimeProfiles.MapsAdministration(RuntimeProfile.ProxyCheck));
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,false));
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true,true));
    }

    [Theory]
    [InlineData("HostRuntime:ProxyPeers","0.0.0.0")]
    [InlineData("HostRuntime:ProxyPeers","10.0.0.0/8")]
    [InlineData("HostRuntime:ProxyPeers","10.1.2.3,10.1.2.3")]
    [InlineData("HostRuntime:ProxyPeers","10.1.2.3, 10.1.2.4")]
    [InlineData("HostRuntime:ProxyPeers","127.0.0.1")]
    [InlineData("HostRuntime:ProxyPeers","8.8.8.8")]
    [InlineData("HostRuntime:ProxyHost","synthetic.scm.azurewebsites.net")]
    [InlineData("HostRuntime:ProxyHost","https://synthetic.azurewebsites.net")]
    [InlineData("ForwardedHeaders_Enabled","true")]
    [InlineData("Administration:Enabled","true")]
    [InlineData("ConnectionStrings:Postgres","synthetic")]
    [InlineData("EmailPublicApi:Enabled","true")]
    public void InvalidConfigurationFailsClosed(string key,string value)
    {
        var config=Settings();
        config[key]=value;
        Assert.Throws<InvalidOperationException>(()=>RuntimeProfiles.Read(config,true));
    }

    [Fact]
    public void OnlyExactPeerHostAndSingleSchemeMatchWithoutMutation()
    {
        var check=ProxyCheckConfiguration.Parse(Settings());
        var http=Request();
        http.Request.Headers["X-Forwarded-For"]="203.0.113.1";
        Assert.True(check.Matches(http));
        Assert.Equal("http",http.Request.Scheme);
        Assert.Equal(IPAddress.Parse("10.1.2.3"),http.Connection.RemoteIpAddress);
        Assert.True(check.Matches(Request("::ffff:10.1.2.3","synthetic.azurewebsites.net:443")));
        Assert.False(check.Matches(Request("10.1.2.4")));
        Assert.False(check.Matches(Request(host:"other.azurewebsites.net")));
        Assert.False(check.Matches(Request(host:"synthetic.azurewebsites.net:80")));
        Assert.False(check.Matches(Request(proto:"http")));
        Assert.False(check.Matches(Request(proto:"https,http")));
        http.Request.Headers["X-Forwarded-Proto"]=new Microsoft.Extensions.Primitives.StringValues(new[]{"https","https"});
        Assert.False(check.Matches(http));
        http=Request();
        http.Request.Scheme="https";
        Assert.False(check.Matches(http));
    }
}
