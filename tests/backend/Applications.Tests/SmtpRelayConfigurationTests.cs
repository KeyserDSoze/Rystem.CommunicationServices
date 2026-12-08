using Microsoft.Extensions.Configuration;
using Rystem.CommunicationServices.Applications.Email;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class SmtpRelayConfigurationTests
{
    private static IConfiguration Settings(string? host="relay.example.net",string? port="587",string? tls="StartTls",
        string? user=null,string? password=null) => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string,string?>
        {
            ["EmailSmtp:Host"]=host,["EmailSmtp:Port"]=port,["EmailSmtp:Tls"]=tls,
            ["EmailSmtp:Username"]=user,["EmailSmtp:Password"]=password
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
