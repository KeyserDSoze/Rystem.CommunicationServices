using System.Net;
using System.Text.Json.Nodes;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Dns.AzureDns;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class AzureDnsZoneProviderContractTests : DnsZoneProviderContractTests
{
    protected override IZoneHarness Create(string zone, IReadOnlyList<string> nameServers) => new FakeAzureDns(zone, nameServers);
}

public sealed class AzureDnsZoneProviderTests
{
    private const string Sub = FakeAzureDns.Subscription;
    private static readonly DnsRecordKey Apex = new("example.test", DnsRecordType.Txt);
    private static readonly DnsRecordKey Dmarc = new("_dmarc.example.test", DnsRecordType.Txt);
    private static DnsSetChange Add(DnsRecordKey key, DnsRecordSet? expected, params string[] values) =>
        new(key, 3600, values, [], expected);

    [Fact]
    public void A_zone_resource_id_is_read_strictly()
    {
        var parsed = AzureDnsZoneId.Parse($"/subscriptions/{Sub}/resourceGroups/My_rg.(1)/providers/Microsoft.Network/dnsZones/Example.TEST");
        Assert.Equal((Guid.Parse(Sub), "My_rg.(1)", "example.test"), (parsed!.SubscriptionId, parsed.ResourceGroup, parsed.ZoneName));
        // Azure spells the fixed segments with either case.
        Assert.Equal(parsed, AzureDnsZoneId.Parse($"/subscriptions/{Sub}/resourcegroups/My_rg.(1)/providers/microsoft.network/dnszones/example.test"));
        Assert.Equal($"/subscriptions/{Sub}/resourceGroups/My_rg.(1)/providers/Microsoft.Network/dnsZones/example.test", parsed.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("example.test")]
    [InlineData($"https://management.azure.com/subscriptions/{Sub}/resourceGroups/rg/providers/Microsoft.Network/dnsZones/example.test")]
    [InlineData($"/subscriptions/{Sub}/resourceGroups/rg/providers/Microsoft.Network/privateDnsZones/example.test")]
    [InlineData($"/subscriptions/{Sub}/resourceGroups/rg/providers/Microsoft.Network/dnsZones/example.test/TXT/@")]
    [InlineData($"/subscriptions/{Sub}/resourceGroups/rg/providers/Microsoft.Network/dnsZones/example.test/")]
    [InlineData($"/subscriptions/{Sub}/resourceGroups/rg/providers/Microsoft.Network/dnsZones/example.test?api-version=1")]
    [InlineData($"/subscriptions/{Sub}/resourceGroups/../providers/Microsoft.Network/dnsZones/example.test")]
    [InlineData($"/subscriptions/{Sub}/resourceGroups/rg%2F/providers/Microsoft.Network/dnsZones/example.test")]
    [InlineData($"/subscriptions/{Sub}/resourceGroups/rg/providers/Microsoft.Network/dnsZones/localhost")]
    [InlineData("/subscriptions/not-a-guid/resourceGroups/rg/providers/Microsoft.Network/dnsZones/example.test")]
    public void Anything_else_is_not_a_zone(string? value) => Assert.Null(AzureDnsZoneId.Parse(value));

    [Fact]
    public async Task Documented_responses_are_read()
    {
        using var azure = new FakeAzureDns();
        azure.Intercept = request => Task.FromResult(request.Uri.AbsolutePath.EndsWith("/dnsZones/example.test", StringComparison.Ordinal)
            ? FakeAzureDns.Json(HttpStatusCode.OK, JsonNode.Parse(File.ReadAllText(
                Path.Combine(AppContext.BaseDirectory, "Fixtures", "Dns", "AzureDns", "zone.json")))!) : null);
        azure.SeedFixture("TXT", "@", "apex-txt.json");
        azure.SeedFixture("MX", "bounce", "mx.json");
        azure.SeedFixture("CNAME", "www", "alias.json");
        var info = await azure.Provider.CheckAccessAsync(default);
        Assert.Equal(["ns1-01.azure-dns.com", "ns2-01.azure-dns.net", "ns3-01.azure-dns.org", "ns4-01.azure-dns.info"], info.NameServers);
        var read = await azure.Provider.ReadAsync([Apex, new("bounce.example.test", DnsRecordType.Mx),
            new("www.example.test", DnsRecordType.Cname)], default);
        Assert.Equal(DnsProviderStatus.Success, read.Status);
        Assert.Equal(["site-verification=synthetic", "v=spf1 include:spf.other.test ~all"], read.Sets[0].Values);
        Assert.Equal((300, "11111111-1111-4111-8111-111111111111", false), (read.Sets[0].Ttl, read.Sets[0].Version, read.Sets[0].Unmanaged));
        Assert.Equal(["10 mx.platform.test"], read.Sets[1].Values);
        Assert.True(read.Sets[2].Unmanaged);
        Assert.All(azure.Requests, request => Assert.Equal(("https", "management.azure.com"), (request.Uri.Scheme, request.Uri.Host)));
    }

    [Fact]
    public async Task A_write_keeps_segments_metadata_and_ttl_and_is_conditional()
    {
        using var azure = new FakeAzureDns();
        azure.SeedFixture("TXT", "@", "apex-txt.json");
        var before = (await azure.Provider.ReadAsync([Apex], default)).Sets.Single();
        var long_ = "v=DKIM1; k=rsa; p=" + new string('B', 500);
        Assert.Equal(DnsProviderStatus.Success, Assert.Single((await azure.Provider.ApplyAsync([Add(Apex, before, long_)], default)).Changes).Status);
        var put = Assert.Single(azure.Requests, x => x.Method == "PUT");
        Assert.Equal("11111111-1111-4111-8111-111111111111", put.IfMatch);
        Assert.EndsWith("/dnsZones/example.test/TXT/@", Uri.UnescapeDataString(put.Uri.AbsolutePath));
        var properties = JsonNode.Parse(put.Body)!["properties"]!;
        Assert.Equal(300, properties["TTL"]!.GetValue<int>());
        Assert.Equal("web-team", properties["metadata"]!["owner"]!.GetValue<string>());
        var records = properties["TXTRecords"]!.AsArray().Select(x => x!["value"]!.AsArray().Select(v => v!.GetValue<string>()).ToArray()).ToArray();
        Assert.Equal(["site-verification=", "synthetic"], records[0]);
        Assert.Equal(["v=spf1 include:spf.other.test ~all"], records[1]);
        Assert.All(records[2], segment => Assert.InRange(segment.Length, 1, 255));
        Assert.Equal(long_, string.Concat(records[2]));
    }

    [Fact]
    public async Task A_new_set_is_written_only_if_still_absent()
    {
        using var azure = new FakeAzureDns();
        await azure.Provider.ApplyAsync([Add(Dmarc, null, "v=DMARC1; p=none")], default);
        var put = Assert.Single(azure.Requests, x => x.Method == "PUT");
        Assert.Equal(("*", (string?)null), (put.IfNoneMatch, put.IfMatch));
        Assert.EndsWith("/TXT/_dmarc", put.Uri.AbsolutePath);
    }

    [Theory]
    [InlineData(500, DnsProviderStatus.Uncertain)]
    [InlineData(429, DnsProviderStatus.RateLimited)]
    [InlineData(400, DnsProviderStatus.Unavailable)]
    public async Task A_write_is_sent_once(int status, DnsProviderStatus expected)
    {
        using var azure = new FakeAzureDns();
        azure.Intercept = request => Task.FromResult(request.Method == "PUT"
            ? FakeAzureDns.Error((HttpStatusCode)status, "Synthetic") : null);
        var result = await azure.Provider.ApplyAsync([Add(Dmarc, null, "value")], default);
        Assert.Equal(expected, Assert.Single(result.Changes).Status);
        Assert.Single(azure.Requests, x => x.Method == "PUT");
    }

    [Theory]
    [InlineData(500, 3)]
    [InlineData(429, 1)]
    public async Task A_read_is_retried_only_for_a_passing_fault(int status, int attempts)
    {
        using var azure = new FakeAzureDns();
        azure.Intercept = _ => Task.FromResult<HttpResponseMessage?>(FakeAzureDns.Error((HttpStatusCode)status, "Synthetic"));
        await azure.Provider.CheckAccessAsync(default);
        Assert.Equal(attempts, azure.Requests.Count);
    }

    [Fact]
    public async Task An_oversized_answer_and_a_redirect_are_not_accepted()
    {
        using var azure = new FakeAzureDns();
        azure.Intercept = _ => Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.OK)
            { Content = new StringContent("{\"padding\":\"" + new string('x', 2_000_000) + "\"}") });
        Assert.Equal(DnsProviderStatus.Unavailable, (await azure.Provider.CheckAccessAsync(default)).Status);
        azure.Requests.Clear();
        azure.Intercept = _ =>
        {
            var moved = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            moved.Headers.Location = new("https://attacker.example.test/");
            return Task.FromResult<HttpResponseMessage?>(moved);
        };
        Assert.Equal(DnsProviderStatus.Unavailable, (await azure.Provider.CheckAccessAsync(default)).Status);
        Assert.All(azure.Requests, request => Assert.Equal("management.azure.com", request.Uri.Host));
    }

    [Fact]
    public async Task A_provider_that_does_not_answer_ends_at_the_deadline()
    {
        using var azure = new FakeAzureDns();
        azure.Intercept = async request =>
        {
            if (request.Method == "PUT") await Task.Delay(TimeSpan.FromSeconds(30));
            return null;
        };
        using var provider = new AzureDnsZoneProvider(FakeAzureDns.Id(), new SyntheticTokenCredential(), azure,
            TimeSpan.FromMilliseconds(500));
        var result = await provider.ApplyAsync([Add(Dmarc, null, "value")], default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(DnsProviderStatus.Uncertain, Assert.Single(result.Changes).Status);
    }

    [Fact]
    public async Task A_service_principal_signs_in_at_the_fixed_authority()
    {
        using var azure = new FakeAzureDns();
        var directory = Guid.NewGuid();
        var application = Guid.NewGuid();
        using var provider = new AzureDnsZoneProvider(FakeAzureDns.Id(),
            AzureDnsCredentialFactory.ServicePrincipal(directory, application, azure.Secret, azure), azure);
        Assert.Equal(DnsProviderStatus.Success, (await provider.CheckAccessAsync(default)).Status);
        var token = Assert.Single(azure.Requests, x => x.Method == "POST");
        Assert.Equal(("login.microsoftonline.com", $"/{directory}/oauth2/v2.0/token"), (token.Uri.Host, token.Uri.AbsolutePath));
        Assert.Contains("client_id=" + application, token.Body);
        // The Resource Manager SDK asks for its audience, which ends with a slash, plus "/.default".
        Assert.Contains("scope=https%3A%2F%2Fmanagement.azure.com%2F%2F.default", token.Body);
        Assert.All(azure.Requests.Where(x => x != token), x => Assert.DoesNotContain(azure.Secret, x.Body + x.Uri));
    }

    [Fact]
    public async Task A_wrong_secret_is_unauthorized_and_nothing_is_written()
    {
        using var azure = new FakeAzureDns();
        using var provider = new AzureDnsZoneProvider(FakeAzureDns.Id(),
            AzureDnsCredentialFactory.ServicePrincipal(Guid.NewGuid(), Guid.NewGuid(), "wrong-secret", azure), azure);
        Assert.Equal(DnsProviderStatus.Unauthorized, (await provider.CheckAccessAsync(default)).Status);
        Assert.Equal(DnsProviderStatus.Unauthorized, (await provider.ReadAsync([Dmarc], default)).Status);
        Assert.Equal(DnsProviderStatus.Unauthorized,
            Assert.Single((await provider.ApplyAsync([Add(Dmarc, null, "value")], default)).Changes).Status);
        Assert.DoesNotContain(azure.Requests, x => x.Uri.Host == "management.azure.com");
    }

    [Fact]
    public async Task A_managed_identity_uses_the_configured_client_id_and_no_secret()
    {
        using var azure = new FakeAzureDns();
        var clientId = Guid.NewGuid().ToString();
        using var provider = new AzureDnsZoneProvider(FakeAzureDns.Id(),
            AzureDnsCredentialFactory.ManagedIdentity(clientId, azure), azure);
        Assert.Equal(DnsProviderStatus.Success, (await provider.CheckAccessAsync(default)).Status);
        var token = azure.Requests.First(x => x.Uri.Host == "169.254.169.254");
        Assert.Contains("client_id=" + clientId, token.Uri.Query);
        Assert.DoesNotContain(azure.Requests, x => x.Uri.Host == "login.microsoftonline.com");
    }
}
