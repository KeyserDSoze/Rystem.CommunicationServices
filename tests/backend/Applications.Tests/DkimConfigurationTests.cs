using Microsoft.Extensions.Configuration;
using Rystem.CommunicationServices.Applications.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class DkimConfigurationTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("key-1", "invalid")]
    [InlineData("key-1", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    public void Missing_or_invalid_wrapping_configuration_fails_closed(string? id, string? key)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["EmailDkim:WrappingKeyId"] = id,
            ["EmailDkim:WrappingKeyBase64"] = key
        }).Build();
        Assert.Throws<InvalidOperationException>(() => DkimConfiguration.Create(config));
    }
}
