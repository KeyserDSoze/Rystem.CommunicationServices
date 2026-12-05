using System.Net;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class DnssecLabFactAttribute : FactAttribute
{
    public DnssecLabFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("DNSSEC_LAB_PORT") is null)
            Skip = "Requires the isolated BIND/Unbound DNSSEC lab (dedicated CI job).";
    }
}

public sealed class ValidatingResolverTests
{
    private static IPEndPoint Endpoint => new(IPAddress.Loopback,
        int.Parse(Environment.GetEnvironmentVariable("DNSSEC_LAB_PORT")!, System.Globalization.CultureInfo.InvariantCulture));

    [DnssecLabFact]
    public async Task Valid_signatures_and_authenticated_denial_are_accepted()
    {
        var strict = new DnsDomainResolver(Endpoint, true);
        var normal = new DnsDomainResolver(Endpoint, false);
        Assert.Equal(new[] { "signed-proof" }, await normal.ReadTxtAsync("good.rystem-dnssec.test", CancellationToken.None));
        Assert.Equal(new[] { "signed-proof" }, await strict.ReadTxtAsync("good.rystem-dnssec.test", CancellationToken.None));
        Assert.Empty((await strict.ReadTxtAsync("absent.rystem-dnssec.test", CancellationToken.None))!);
    }

    [DnssecLabFact]
    public async Task Tampered_signed_txt_is_rejected_even_without_strict_ad_requirement()
    {
        var normal = new DnsDomainResolver(Endpoint, false);
        var strict = new DnsDomainResolver(Endpoint, true);
        Assert.Null(await normal.ReadTxtAsync("bogus.rystem-dnssec.test", CancellationToken.None));
        Assert.Null(await strict.ReadTxtAsync("bogus.rystem-dnssec.test", CancellationToken.None));
    }
}
