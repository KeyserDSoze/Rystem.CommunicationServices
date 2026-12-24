using Rystem.CommunicationServices.Infrastructures.Dns.AzureDns;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>The local stack's simulated provider cannot be switched on in an ordinary build.</summary>
public sealed class DnsSimulatorGateTests : DnsProvisioningFixture
{
    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public async Task A_simulator_address_stops_an_ordinary_build_from_starting(string provisioning)
    {
        await using var host = ProvisioningHost(new()
        {
            ["EmailDns:Provisioning:Enabled"] = provisioning,
            ["EmailDns:Provisioning:AzureDns:SimulatorUrl"] = "http://azure-dns-simulator:8080"
        });
        var refused = Assert.ThrowsAny<Exception>(() => host.CreateClient());
        Assert.Contains("EmailDns:Provisioning:AzureDns:SimulatorUrl", refused.ToString());
        Assert.Null(typeof(AzureDnsHttp).Assembly.GetType(typeof(AzureDnsHttp).Namespace + ".SimulatedAzureDns"));
    }
}
