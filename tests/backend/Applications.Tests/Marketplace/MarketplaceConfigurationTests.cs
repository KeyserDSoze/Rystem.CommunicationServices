using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Rystem.CommunicationServices.Applications.Marketplace;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Marketplace;

/// <summary>What a production process needs before it starts (013-AC-02).</summary>
public sealed class MarketplaceConfigurationTests
{
    [Fact]
    public void Production_sign_in_with_Microsoft_needs_the_client_secret()
    {
        var settings = new Dictionary<string, string?>
        {
            ["Marketplace:Enabled"] = "true", ["HostRuntime:Profile"] = "Administration",
            ["Marketplace:PortalUrl"] = "https://portal.example.test",
            ["Marketplace:Entra:ClientId"] = Guid.NewGuid().ToString()
        };
        var production = new HostingEnvironment { EnvironmentName = Environments.Production };
        void Validate() => MarketplaceConfiguration.Validate(
            new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), production);

        Assert.Throws<InvalidOperationException>(Validate);
        settings["Marketplace:Entra:ClientSecret"] = "client-secret-0123456789";
        Validate();
    }

    [Fact]
    public void Sent_email_is_reported_as_email_sent_unless_another_tag_is_configured()
    {
        static IReadOnlyDictionary<string, string> Tags(params (string Key, string Value)[] settings) =>
            MarketplaceConfiguration.Meters(new ConfigurationBuilder()
                .AddInMemoryCollection(settings.ToDictionary(x => x.Key, x => (string?)x.Value)).Build()).Tags;

        Assert.Equal([new("email", "email_sent")], Tags());
        Assert.Equal([new("email", "mail.sent-2")], Tags(("Marketplace:Tags:Email", "mail.sent-2")));
    }

    [Theory]
    [InlineData("Dispatch", "")]
    [InlineData("Dispatch", "two words")]
    [InlineData("Administration", "a/b")]
    public void A_tag_that_is_not_a_code_stops_the_host(string profile, string tag)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Marketplace:Enabled"] = "true", ["HostRuntime:Profile"] = profile, ["Marketplace:Tags:Email"] = tag,
            ["Marketplace:HubUrl"] = "https://hub.example.test", ["Marketplace:HubApiKey"] = new string('h', 32),
            ["Marketplace:PortalUrl"] = "https://portal.example.test",
            ["Marketplace:Entra:ClientId"] = Guid.NewGuid().ToString(),
            ["Marketplace:Entra:ClientSecret"] = "client-secret-0123456789"
        };

        var refused = Assert.Throws<InvalidOperationException>(() => MarketplaceConfiguration.Validate(
            new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
            new HostingEnvironment { EnvironmentName = Environments.Production }));
        Assert.Contains("Marketplace:Tags", refused.Message);
    }
}
