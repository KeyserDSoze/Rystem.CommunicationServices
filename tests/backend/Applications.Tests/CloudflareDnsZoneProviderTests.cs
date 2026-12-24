using System.Net;
using System.Text.Json.Nodes;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Dns.Cloudflare;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class CloudflareDnsZoneProviderContractTests : DnsZoneProviderContractTests
{
    // Cloudflare's API has no conditional write: only a removal can notice that the record is gone.
    protected override bool DetectsConcurrentAdditions => false;
    protected override IZoneHarness Create(string zone, IReadOnlyList<string> nameServers) => new FakeCloudflare(zone, nameServers);
}

public sealed class CloudflareDnsZoneProviderTests
{
    private const string Id = FakeCloudflare.ZoneId;
    private static readonly DnsRecordKey Apex = new("example.test", DnsRecordType.Txt);
    private static readonly DnsRecordKey Dmarc = new("_dmarc.example.test", DnsRecordType.Txt);
    private static DnsSetChange Add(DnsRecordKey key, DnsRecordSet? expected, params string[] values) =>
        new(key, 3600, values, [], expected);
    private static async Task<DnsProviderStatus> Apply(FakeCloudflare zone, DnsSetChange change) =>
        Assert.Single((await zone.Provider.ApplyAsync([change], default)).Changes).Status;

    [Fact]
    public void A_zone_is_named_by_its_identifier_and_name()
    {
        var parsed = CloudflareZone.Parse($"cloudflare/{Id}/Example.TEST");
        Assert.Equal((Id, "example.test"), (parsed!.ZoneId, parsed.ZoneName));
        Assert.Equal($"cloudflare/{Id}/example.test", parsed.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("example.test")]
    [InlineData(Id)]
    [InlineData($"cloudflare/{Id}")]
    [InlineData($"cloudflare/{Id}/localhost")]
    [InlineData($"cloudflare/{Id}/example.test/dns_records")]
    [InlineData($"cloudflare/{Id}/example.test?per_page=1")]
    [InlineData($"cloudflare/{Id}/../example.test")]
    [InlineData("cloudflare/023E105F4ECEF8AD9CA31A8372D0C353/example.test")]
    [InlineData("cloudflare/023e105f4ecef8ad9ca31a8372d0c35/example.test")]
    [InlineData($"route53/{Id}/example.test")]
    public void Anything_else_is_not_a_zone(string? value) => Assert.Null(CloudflareZone.Parse(value));

    [Fact]
    public async Task Documented_responses_are_read()
    {
        using var zone = new FakeCloudflare();
        zone.Intercept = request => Task.FromResult(request.Uri.AbsolutePath.EndsWith("/zones/" + Id, StringComparison.Ordinal)
            ? FakeProviderHttp.Json(HttpStatusCode.OK, JsonNode.Parse(FakeProviderHttp.Fixture("Cloudflare", "zone.json"))!)
            : request.Uri.AbsolutePath.EndsWith("/dns_records", StringComparison.Ordinal)
                ? FakeProviderHttp.Json(HttpStatusCode.OK, JsonNode.Parse(FakeProviderHttp.Fixture("Cloudflare", "apex-txt.json"))!)
                : null);
        var info = await zone.Provider.CheckAccessAsync(default);
        Assert.Equal(["bob.ns.cloudflare.com", "lola.ns.cloudflare.com"], info.NameServers);
        var read = await zone.Provider.ReadAsync([Apex], default);
        Assert.Equal(DnsProviderStatus.Success, read.Status);
        var set = Assert.Single(read.Sets);
        Assert.Equal(["site-verification=synthetic", "v=spf1 include:spf.other.test ~all"], set.Values);
        Assert.Equal((300, false), (set.Ttl, set.Unmanaged));
        var list = Assert.Single(zone.Requests, x => x.Uri.AbsolutePath.EndsWith("/dns_records", StringComparison.Ordinal));
        Assert.Contains("name.exact=example.test", list.Uri.Query);
        Assert.Contains("type=TXT", list.Uri.Query);
        Assert.All(zone.Requests, request => Assert.Equal(("https", "api.cloudflare.com", "Bearer " + FakeCloudflare.Token),
            (request.Uri.Scheme, request.Uri.Host, request.Authorization)));
    }

    [Fact]
    public async Task A_replacement_is_one_batch_that_deletes_only_the_old_value_by_its_identifier()
    {
        using var zone = new FakeCloudflare();
        zone.Seed(Apex, 300, "site-verification=synthetic", "v=spf1 include:old.test ~all");
        var before = (await zone.Provider.ReadAsync([Apex], default)).Sets.Single();
        var old = zone.Records[1]["id"]!.GetValue<string>();
        Assert.Equal(DnsProviderStatus.Success, await Apply(zone,
            new(Apex, 3600, ["v=spf1 include:new.test ~all"], ["v=spf1 include:old.test ~all"], before)));
        var write = Assert.Single(zone.Requests, x => x.Method == "POST");
        Assert.EndsWith($"/zones/{Id}/dns_records/batch", write.Uri.AbsolutePath);
        var body = JsonNode.Parse(write.Body)!;
        Assert.Equal(old, Assert.Single(body["deletes"]!.AsArray())!["id"]!.GetValue<string>());
        var post = Assert.Single(body["posts"]!.AsArray())!;
        Assert.Equal(("TXT", "example.test", "\"v=spf1 include:new.test ~all\"", 300, false),
            (post["type"]!.GetValue<string>(), post["name"]!.GetValue<string>(), post["content"]!.GetValue<string>(),
                post["ttl"]!.GetValue<int>(), post["proxied"]!.GetValue<bool>()));
        Assert.Null(body["patches"]);
        Assert.Null(body["puts"]);
    }

    [Fact]
    public async Task Long_text_is_split_into_quoted_strings_and_mx_keeps_its_priority_apart()
    {
        using var zone = new FakeCloudflare();
        var value = "v=DKIM1; k=rsa; p=" + new string('B', 500);
        await Apply(zone, Add(Dmarc, null, value));
        await Apply(zone, Add(new("bounce.example.test", DnsRecordType.Mx), null, "10 mx.platform.test"));
        var content = zone.Records[0]["content"]!.GetValue<string>();
        Assert.StartsWith("\"v=DKIM1;", content);
        Assert.Contains("\" \"", content);
        Assert.Equal((10, "mx.platform.test"), (zone.Records[1]["priority"]!.GetValue<int>(), zone.Records[1]["content"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("proxied")]
    [InlineData("read_only")]
    [InlineData("email_routing")]
    public async Task A_proxied_or_locked_record_is_left_to_its_owner(string kind)
    {
        using var zone = new FakeCloudflare();
        var key = new DnsRecordKey("www.example.test", DnsRecordType.Cname);
        zone.Seed(key, 1, "host.other.test");
        if (kind == "proxied") zone.Records[0]["proxied"] = true;
        else zone.Records[0]["meta"] = new JsonObject { [kind] = true };
        Assert.True(Assert.Single((await zone.Provider.ReadAsync([key], default)).Sets).Unmanaged);
    }

    [Fact]
    public async Task A_zone_identifier_of_another_domain_is_not_used()
    {
        using var zone = new FakeCloudflare { ReportedName = "somebody-else.test" };
        Assert.Equal(DnsProviderStatus.ZoneNotFound, (await zone.Provider.CheckAccessAsync(default)).Status);
        Assert.Equal(DnsProviderStatus.ZoneNotFound, (await zone.Provider.ReadAsync([Apex], default)).Status);
        Assert.Equal(DnsProviderStatus.ZoneNotFound, await Apply(zone, Add(Dmarc, null, "value")));
        Assert.DoesNotContain(zone.Requests, x => x.Method != "GET");
        Assert.Empty(zone.Records);
    }

    [Theory]
    [InlineData(500, DnsProviderStatus.Uncertain)]
    [InlineData(429, DnsProviderStatus.RateLimited)]
    [InlineData(400, DnsProviderStatus.Unavailable)]
    public async Task A_write_is_sent_once(int status, DnsProviderStatus expected)
    {
        using var zone = new FakeCloudflare();
        zone.Intercept = request => Task.FromResult(request.Method == "POST" ? FakeCloudflare.Error((HttpStatusCode)status, 1004) : null);
        Assert.Equal(expected, await Apply(zone, Add(Dmarc, null, "value")));
        Assert.Single(zone.Requests, x => x.Method == "POST");
    }

    [Theory]
    [InlineData(500, 3)]
    [InlineData(429, 1)]
    public async Task A_read_is_retried_only_for_a_passing_fault(int status, int attempts)
    {
        using var zone = new FakeCloudflare();
        zone.Intercept = _ => Task.FromResult<HttpResponseMessage?>(FakeCloudflare.Error((HttpStatusCode)status, 1000));
        await zone.Provider.CheckAccessAsync(default);
        Assert.Equal(attempts, zone.Requests.Count);
    }

    [Theory]
    [InlineData(400, 6003)]
    [InlineData(400, 9109)]
    [InlineData(403, 10000)]
    public async Task A_token_the_service_will_not_take_is_unauthorized(int status, int code)
    {
        using var zone = new FakeCloudflare();
        zone.Intercept = _ => Task.FromResult<HttpResponseMessage?>(FakeCloudflare.Error((HttpStatusCode)status, code));
        Assert.Equal(DnsProviderStatus.Unauthorized, (await zone.Provider.CheckAccessAsync(default)).Status);
    }

    [Fact]
    public async Task A_redirect_is_not_followed_and_an_oversized_answer_is_refused()
    {
        using var zone = new FakeCloudflare();
        zone.Intercept = _ =>
        {
            var moved = new HttpResponseMessage(HttpStatusCode.Found);
            moved.Headers.Location = new("https://attacker.example/");
            return Task.FromResult<HttpResponseMessage?>(moved);
        };
        Assert.Equal(DnsProviderStatus.Unavailable, (await zone.Provider.CheckAccessAsync(default)).Status);
        Assert.All(zone.Requests, x => Assert.Equal("api.cloudflare.com", x.Uri.Host));
        zone.Intercept = _ => Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.OK)
            { Content = new StringContent(new string(' ', 2 * 1024 * 1024)) });
        Assert.Equal(DnsProviderStatus.Unavailable, (await zone.Provider.CheckAccessAsync(default)).Status);
    }
}
