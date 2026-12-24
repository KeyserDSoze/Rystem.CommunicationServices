using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Dns.GoogleCloudDns;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

[Collection("DKIM signing")]
public sealed class GoogleCloudDnsZoneProviderContractTests : DnsZoneProviderContractTests
{
    protected override IZoneHarness Create(string zone, IReadOnlyList<string> nameServers) => new FakeGoogleCloudDns(zone, nameServers);
}

[Collection("DKIM signing")]
public sealed class GoogleCloudDnsZoneProviderTests
{
    private const string Project = FakeGoogleCloudDns.Project;
    private const string Managed = FakeGoogleCloudDns.ManagedZone;
    private static readonly DnsRecordKey Apex = new("example.test", DnsRecordType.Txt);
    private static readonly DnsRecordKey Dmarc = new("_dmarc.example.test", DnsRecordType.Txt);
    private static DnsSetChange Add(DnsRecordKey key, DnsRecordSet? expected, params string[] values) =>
        new(key, 3600, values, [], expected);
    private static async Task<DnsProviderStatus> Apply(FakeGoogleCloudDns zone, DnsSetChange change) =>
        Assert.Single((await zone.Provider.ApplyAsync([change], default)).Changes).Status;

    [Fact]
    public void A_zone_is_named_by_project_zone_and_name()
    {
        var parsed = GoogleCloudDnsZone.Parse($"google/{Project}/{Managed}/Example.TEST");
        Assert.Equal((Project, Managed, "example.test"), (parsed!.Project, parsed.ManagedZone, parsed.ZoneName));
        Assert.Equal($"google/{Project}/{Managed}/example.test", parsed.ToString());
        Assert.NotNull(GoogleCloudDnsZone.Parse($"google/{Project}/1234567890123456789/example.test"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData($"google/{Project}/{Managed}")]
    [InlineData($"google/{Project}/{Managed}/localhost")]
    [InlineData($"google/{Project}/{Managed}/example.test/rrsets")]
    [InlineData($"google/{Project}/../example.test")]
    [InlineData($"google/../{Managed}/example.test")]
    [InlineData($"google/{Project}/Zone_1/example.test")]
    [InlineData($"google/{Project}?x=1/{Managed}/example.test")]
    [InlineData($"azure/{Project}/{Managed}/example.test")]
    public void Anything_else_is_not_a_zone(string? value) => Assert.Null(GoogleCloudDnsZone.Parse(value));

    [Fact]
    public void Only_what_signing_in_needs_is_kept_from_a_key_file()
    {
        var account = GoogleServiceAccount.FromKeyFile(FakeGoogleCloudDns.KeyFile())!;
        var stored = account.ToSecret();
        using var document = JsonDocument.Parse(stored);
        Assert.Equal(["client_email", "private_key", "private_key_id"],
            document.RootElement.EnumerateObject().Select(x => x.Name).Order());
        Assert.DoesNotContain("attacker", stored);
        Assert.Equal(FakeGoogleCloudDns.Email, GoogleServiceAccount.FromSecret(stored)!.Email);
        Assert.DoesNotContain("PRIVATE", account.ToString());
    }

    [Fact]
    public void Anything_but_a_service_account_key_is_refused()
    {
        Assert.Null(GoogleServiceAccount.FromKeyFile(null));
        Assert.Null(GoogleServiceAccount.FromKeyFile("not json"));
        Assert.Null(GoogleServiceAccount.FromKeyFile("[]"));
        Assert.Null(GoogleServiceAccount.FromKeyFile(FakeGoogleCloudDns.KeyFile(type: "authorized_user")));
        Assert.Null(GoogleServiceAccount.FromKeyFile(FakeGoogleCloudDns.KeyFile(privateKey: "-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----")));
        using var small = System.Security.Cryptography.RSA.Create(1024);
        Assert.Null(GoogleServiceAccount.FromKeyFile(FakeGoogleCloudDns.KeyFile(privateKey: small.ExportPkcs8PrivateKeyPem())));
    }

    [Fact]
    public async Task It_signs_in_at_googles_address_whatever_the_key_file_says()
    {
        using var zone = new FakeGoogleCloudDns();
        Assert.Equal(DnsProviderStatus.Success, (await zone.Provider.CheckAccessAsync(default)).Status);
        await zone.Provider.ReadAsync([Apex], default);
        Assert.Equal("https://oauth2.googleapis.com/token", zone.Requests[0].Uri.AbsoluteUri);
        Assert.All(zone.Requests.Skip(1), x => Assert.Equal(("https", "dns.googleapis.com"), (x.Uri.Scheme, x.Uri.Host)));
        // One token for the whole operation.
        var claims = Assert.Single(zone.Claims);
        Assert.Equal("https://oauth2.googleapis.com/token", claims["aud"]!.GetValue<string>());
        Assert.Equal("https://www.googleapis.com/auth/ndev.clouddns.readwrite", claims["scope"]!.GetValue<string>());
        Assert.InRange(claims["exp"]!.GetValue<long>() - claims["iat"]!.GetValue<long>(), 1, 3600);
    }

    [Theory]
    [InlineData(400, DnsProviderStatus.Unauthorized)]
    [InlineData(401, DnsProviderStatus.Unauthorized)]
    [InlineData(429, DnsProviderStatus.RateLimited)]
    [InlineData(500, DnsProviderStatus.Unavailable)]
    public async Task A_refused_sign_in_is_reported_and_nothing_is_written(int status, DnsProviderStatus expected)
    {
        using var zone = new FakeGoogleCloudDns();
        zone.Intercept = request => Task.FromResult(request.Uri.Host == "oauth2.googleapis.com"
            ? FakeProviderHttp.Json((HttpStatusCode)status, new JsonObject { ["error"] = "invalid_grant" }) : null);
        Assert.Equal(expected, await Apply(zone, Add(Dmarc, null, "value")));
        Assert.All(zone.Requests, x => Assert.Equal("oauth2.googleapis.com", x.Uri.Host));
    }

    [Fact]
    public async Task Documented_responses_are_read()
    {
        using var zone = new FakeGoogleCloudDns();
        zone.Intercept = request => Task.FromResult(request.Uri.AbsolutePath.EndsWith("/managedZones/" + Managed, StringComparison.Ordinal)
            ? FakeProviderHttp.Json(HttpStatusCode.OK, JsonNode.Parse(FakeProviderHttp.Fixture("GoogleCloudDns", "zone.json"))!)
            : request.Uri.AbsolutePath.EndsWith("/rrsets", StringComparison.Ordinal)
                ? FakeProviderHttp.Json(HttpStatusCode.OK, JsonNode.Parse(FakeProviderHttp.Fixture("GoogleCloudDns", "apex-txt.json"))!)
                : null);
        var info = await zone.Provider.CheckAccessAsync(default);
        Assert.Equal(["ns-cloud-a1.googledomains.com", "ns-cloud-a2.googledomains.com", "ns-cloud-a3.googledomains.com",
            "ns-cloud-a4.googledomains.com"], info.NameServers);
        var set = Assert.Single((await zone.Provider.ReadAsync([Apex], default)).Sets);
        Assert.Equal(["site-verification=synthetic", "v=spf1 include:spf.other.test ~all"], set.Values);
        Assert.Equal((300, false), (set.Ttl, set.Unmanaged));
        var list = Assert.Single(zone.Requests, x => x.Uri.AbsolutePath.EndsWith("/rrsets", StringComparison.Ordinal));
        Assert.Equal("?name=example.test.&type=TXT", list.Uri.Query);
    }

    [Fact]
    public async Task A_change_deletes_the_set_as_read_and_adds_it_with_the_other_values_untouched()
    {
        using var zone = new FakeGoogleCloudDns();
        zone.Seed(Apex, 300, "site-verification=synthetic", "v=spf1 include:old.test ~all");
        var before = (await zone.Provider.ReadAsync([Apex], default)).Sets.Single();
        var read = zone.Sets[("example.test.", "TXT")].DeepClone();
        Assert.Equal(DnsProviderStatus.Success, await Apply(zone,
            new(Apex, 3600, ["v=spf1 include:new.test ~all"], ["v=spf1 include:old.test ~all"], before)));
        var write = Assert.Single(zone.Requests, x => x.Method == "POST" && x.Uri.Host == "dns.googleapis.com");
        Assert.EndsWith($"/projects/{Project}/managedZones/{Managed}/changes", write.Uri.AbsolutePath);
        var body = JsonNode.Parse(write.Body)!;
        Assert.True(JsonNode.DeepEquals(read, Assert.Single(body["deletions"]!.AsArray())));
        var addition = Assert.Single(body["additions"]!.AsArray())!;
        Assert.Equal(300, addition["ttl"]!.GetValue<int>());
        Assert.Equal(["\"site-verification=synthetic\"", "\"v=spf1 include:new.test ~all\""],
            addition["rrdatas"]!.AsArray().Select(x => x!.GetValue<string>()));
    }

    [Fact]
    public async Task A_private_zone_or_the_zone_of_another_domain_is_not_used()
    {
        foreach (var zone in new[] { new FakeGoogleCloudDns { Visibility = "private" }, new FakeGoogleCloudDns { ReportedName = "somebody-else.test" } })
        {
            using (zone)
            {
                Assert.Equal(DnsProviderStatus.ZoneNotFound, (await zone.Provider.CheckAccessAsync(default)).Status);
                Assert.Equal(DnsProviderStatus.ZoneNotFound, await Apply(zone, Add(Dmarc, null, "value")));
                Assert.DoesNotContain(zone.Requests, x => x.Method == "POST" && x.Uri.Host == "dns.googleapis.com");
            }
        }
    }

    [Theory]
    [InlineData(500, "backendError", DnsProviderStatus.Uncertain)]
    [InlineData(429, "rateLimitExceeded", DnsProviderStatus.RateLimited)]
    [InlineData(403, "userRateLimitExceeded", DnsProviderStatus.RateLimited)]
    [InlineData(400, "invalid", DnsProviderStatus.Unavailable)]
    public async Task A_write_is_sent_once(int status, string reason, DnsProviderStatus expected)
    {
        using var zone = new FakeGoogleCloudDns();
        zone.Intercept = request => Task.FromResult(request.Method == "POST" && request.Uri.Host == "dns.googleapis.com"
            ? FakeGoogleCloudDns.Error((HttpStatusCode)status, reason) : null);
        Assert.Equal(expected, await Apply(zone, Add(Dmarc, null, "value")));
        Assert.Single(zone.Requests, x => x.Method == "POST" && x.Uri.Host == "dns.googleapis.com");
    }
}
