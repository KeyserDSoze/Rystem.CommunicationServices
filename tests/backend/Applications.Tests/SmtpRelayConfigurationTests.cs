using Microsoft.Extensions.Configuration;
using Rystem.CommunicationServices.Applications.Email;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class SmtpRelayConfigurationTests
{
    private static IConfiguration Settings(string? host="relay.example.net",string? port="587",string? tls="StartTls",
        string? user=null,string? password=null,string? dsn=null) => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string,string?>
        {
            ["EmailSmtp:Host"]=host,["EmailSmtp:Port"]=port,["EmailSmtp:Tls"]=tls,
            ["EmailSmtp:Username"]=user,["EmailSmtp:Password"]=password,["EmailSmtp:DsnReturnPath"]=dsn
        }).Build();

    [Theory]
    [InlineData(null,"587","StartTls")]
    [InlineData("relay.example.net",null,"StartTls")]
    [InlineData("relay.example.net","587",null)]
    [InlineData("relay.example.net","587","None")]
    [InlineData("relay.example.net","587","Auto")]
    [InlineData("relay.example.net","587","1")]
    [InlineData("relay.example.net","0","StartTls")]
    public void Missing_or_unsafe_configuration_is_rejected(string? host,string? port,string? tls)
        => Assert.Throws<InvalidOperationException>(()=>SmtpRelayConfiguration.Create(Settings(host,port,tls)));

    [Theory]
    [InlineData("")]
    [InlineData("Name <feedback@lab.test>")]
    [InlineData("feedback@lab.test\r\n")]
    [InlineData("feedback@LAB.TEST")]
    public void Dsn_requires_canonical_configured_return_path(string address)
        => Assert.Throws<InvalidOperationException>(()=>SmtpRelayConfiguration.Create(Settings(dsn:address)));

    [Fact]
    public void Dsn_is_opt_in_and_return_path_is_redacted()
    {
        Assert.Null(SmtpRelayConfiguration.Create(Settings()).DsnReturnPath);
        var configured=SmtpRelayConfiguration.Create(Settings(dsn:"feedback@lab.test"));
        Assert.Equal("feedback@lab.test",configured.DsnReturnPath);
        Assert.DoesNotContain("feedback@lab.test",System.Text.Json.JsonSerializer.Serialize(configured),StringComparison.Ordinal);
        Assert.DoesNotContain("feedback@lab.test",configured.ToString(),StringComparison.Ordinal);
    }

    [Fact]
    public void Production_policy_requires_paired_credentials_for_both_tls_modes()
    {
        foreach(var mode in new[]{"StartTls","ImplicitTls"})
        {
            Assert.Throws<InvalidOperationException>(()=>SmtpRelayConfiguration.Create(Settings(tls:mode),true));
            Assert.Throws<InvalidOperationException>(()=>SmtpRelayConfiguration.Create(Settings(tls:mode,user:"synthetic"),true));
            Assert.Throws<InvalidOperationException>(()=>SmtpRelayConfiguration.Create(Settings(tls:mode,password:"synthetic"),true));
            Assert.Equal("synthetic",SmtpRelayConfiguration.Create(
                Settings(tls:mode,user:"synthetic",password:"synthetic-secret"),true).Username);
            Assert.Null(SmtpRelayConfiguration.Create(Settings(tls:mode),false).Username);
        }
    }

    [Fact]
    public void Explicit_tls_modes_and_paired_credentials_only()
    {
        Assert.Equal(SmtpRelayTls.StartTls,SmtpRelayConfiguration.Create(Settings()).Tls);
        var secure=SmtpRelayConfiguration.Create(Settings(port:"465",tls:"ImplicitTls",user:"test-user",password:"test-password"));
        Assert.Equal(SmtpRelayTls.ImplicitTls,secure.Tls);
        Assert.Equal(465,secure.Port);
        Assert.Throws<InvalidOperationException>(()=>SmtpRelayConfiguration.Create(Settings(user:"test-user")));
    }
}
