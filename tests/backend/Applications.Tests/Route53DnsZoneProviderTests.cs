using System.Net;
using System.Text;
using System.Xml.Linq;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Dns.Route53;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class Route53DnsZoneProviderContractTests : DnsZoneProviderContractTests
{
    protected override IZoneHarness Create(string zone, IReadOnlyList<string> nameServers) => new FakeRoute53(zone, nameServers);
}

public sealed class Route53DnsZoneProviderTests
{
    private const string Id = FakeRoute53.ZoneId;
    private static readonly DnsRecordKey Apex = new("example.test", DnsRecordType.Txt);
    private static readonly DnsRecordKey Dmarc = new("_dmarc.example.test", DnsRecordType.Txt);
    private static readonly XNamespace Ns = FakeRoute53.Ns;
    private static DnsSetChange Add(DnsRecordKey key, DnsRecordSet? expected, params string[] values) =>
        new(key, 3600, values, [], expected);
    private static async Task<DnsProviderStatus> Apply(FakeRoute53 zone, DnsSetChange change) =>
        Assert.Single((await zone.Provider.ApplyAsync([change], default)).Changes).Status;
    private static HttpResponseMessage Fixture(string name) =>
        FakeProviderHttp.Xml(HttpStatusCode.OK, FakeProviderHttp.Fixture("Route53", name));

    [Fact]
    public void A_zone_is_named_by_its_hosted_zone_identifier_and_name()
    {
        var parsed = Route53Zone.Parse($"route53/{Id}/Example.TEST");
        Assert.Equal((Id, "example.test"), (parsed!.HostedZoneId, parsed.ZoneName));
        Assert.Equal($"route53/{Id}/example.test", parsed.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(Id)]
    [InlineData($"route53/{Id}")]
    [InlineData($"route53//hostedzone/{Id}/example.test")]
    [InlineData($"route53/{Id}/localhost")]
    [InlineData($"route53/{Id}/example.test/rrset")]
    [InlineData($"route53/{Id}?x=1/example.test")]
    [InlineData("route53/../example.test")]
    [InlineData($"cloudflare/{Id}/example.test")]
    public void Anything_else_is_not_a_zone(string? value) => Assert.Null(Route53Zone.Parse(value));

    // Expected signatures computed with botocore 1.45.8 for the same key, time and requests.
    [Theory]
    [InlineData("GET", "rrset?maxitems=1&name=_dmarc.example.test.&type=TXT", null,
        "bf68171cd62317358bc51faf7d8346d6907d55ada164da3f863bdb41f1240fee")]
    [InlineData("POST", "rrset/", "<a>caffè</a>", "2eaba4e8c4090f86616b47fbba00fd170e1b3f487d9695987842af9bc0542dc3")]
    public void Requests_are_signed_as_aws_signature_version_4(string method, string path, string? body, string signature)
    {
        using var request = new HttpRequestMessage(new(method),
            "https://route53.amazonaws.com/2013-04-01/hostedzone/Z1D633PJN98FT9/" + path);
        AwsSignature.Sign(request, body is null ? [] : Encoding.UTF8.GetBytes(body), "AKIDEXAMPLEEXAMPLE00",
            "wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY", new(2015, 8, 30, 12, 36, 0, TimeSpan.Zero));
        Assert.Equal("20150830T123600Z", Assert.Single(request.Headers.GetValues("X-Amz-Date")));
        Assert.Equal("AWS4-HMAC-SHA256 Credential=AKIDEXAMPLEEXAMPLE00/20150830/us-east-1/route53/aws4_request, " +
            "SignedHeaders=host;x-amz-date, Signature=" + signature,
            Assert.Single(request.Headers.GetValues("Authorization")));
    }

    [Fact]
    public async Task Documented_responses_are_read()
    {
        using var zone = new FakeRoute53();
        zone.Intercept = request => Task.FromResult<HttpResponseMessage?>(
            request.Uri.AbsolutePath.EndsWith("/hostedzone/" + Id, StringComparison.Ordinal) ? Fixture("hostedzone.xml")
            : request.Uri.Query.Contains("type=TXT") ? Fixture("apex-txt.xml") : Fixture("alias.xml"));
        var info = await zone.Provider.CheckAccessAsync(default);
        Assert.Equal(["ns-2048.awsdns-64.com", "ns-2049.awsdns-65.net", "ns-2050.awsdns-66.org", "ns-2051.awsdns-67.co.uk"],
            info.NameServers);
        var read = await zone.Provider.ReadAsync([Apex, new("www.example.test", DnsRecordType.Cname)], default);
        Assert.Equal(DnsProviderStatus.Success, read.Status);
        Assert.Equal(["site-verification=synthetic", "caffè \"quoted\"", "v=spf1 include:spf.other.test ~all"], read.Sets[0].Values);
        Assert.Equal((300, false), (read.Sets[0].Ttl, read.Sets[0].Unmanaged));
        Assert.Equal(["host.other.test"], read.Sets[1].Values);
        Assert.True(read.Sets[1].Unmanaged);
    }

    [Fact]
    public async Task A_record_that_merely_follows_the_one_asked_for_is_ignored()
    {
        using var zone = new FakeRoute53();
        zone.Seed(new("zzz.example.test", DnsRecordType.Txt), 300, "other");
        var read = await zone.Provider.ReadAsync([Apex], default);
        Assert.Equal(DnsProviderStatus.Success, read.Status);
        Assert.Empty(read.Sets);
    }

    [Fact]
    public async Task A_change_deletes_the_set_as_it_was_and_creates_it_with_the_other_values_untouched()
    {
        using var zone = new FakeRoute53();
        string[] raw = ["\"site-verification=\" \"synthetic\"", "\"caff\\303\\250 \\\"quoted\\\"\"", "\"v=spf1 include:old.test ~all\""];
        zone.Sets[("example.test.", "TXT")] = new(300, raw);
        var before = (await zone.Provider.ReadAsync([Apex], default)).Sets.Single();
        Assert.Equal(DnsProviderStatus.Success, await Apply(zone,
            new(Apex, 3600, ["v=spf1 include:new.test ~all"], ["v=spf1 include:old.test ~all"], before)));
        var write = Assert.Single(zone.Requests, x => x.Method == "POST");
        Assert.EndsWith($"/hostedzone/{Id}/rrset/", write.Uri.AbsolutePath);
        var changes = XDocument.Parse(write.Body).Root!.Element(Ns + "ChangeBatch")!.Element(Ns + "Changes")!.Elements().ToArray();
        Assert.Equal(["DELETE", "CREATE"], changes.Select(x => x.Element(Ns + "Action")!.Value));
        Assert.All(changes, x => Assert.Equal("300", x.Element(Ns + "ResourceRecordSet")!.Element(Ns + "TTL")!.Value));
        string[] Values(XElement change) => change.Descendants(Ns + "Value").Select(x => x.Value).ToArray();
        Assert.Equal(raw, Values(changes[0]));
        Assert.Equal([raw[0], raw[1], "\"v=spf1 include:new.test ~all\""], Values(changes[1]));
    }

    [Fact]
    public async Task A_new_value_is_written_as_escaped_quoted_strings()
    {
        using var zone = new FakeRoute53();
        await Apply(zone, Add(Dmarc, null, "a \"b\" \\ è " + new string('x', 300)));
        var raw = Assert.Single(zone.Sets[("_dmarc.example.test.", "TXT")].Raw);
        Assert.StartsWith("\"a \\\"b\\\" \\\\ \\303\\250 ", raw);
        Assert.Contains("\" \"", raw);
        Assert.Equal("a \"b\" \\ è " + new string('x', 300), (await zone.Provider.ReadAsync([Dmarc], default)).Sets.Single().Values[0]);
    }

    [Fact]
    public async Task A_private_zone_or_the_zone_of_another_domain_is_not_used()
    {
        foreach (var zone in new[] { new FakeRoute53 { Private = true }, new FakeRoute53 { ReportedName = "somebody-else.test" } })
        {
            using (zone)
            {
                Assert.Equal(DnsProviderStatus.ZoneNotFound, (await zone.Provider.CheckAccessAsync(default)).Status);
                Assert.Equal(DnsProviderStatus.ZoneNotFound, await Apply(zone, Add(Dmarc, null, "value")));
                Assert.DoesNotContain(zone.Requests, x => x.Method != "GET");
            }
        }
    }

    [Theory]
    [InlineData(500, "InternalError", DnsProviderStatus.Uncertain)]
    [InlineData(400, "Throttling", DnsProviderStatus.RateLimited)]
    [InlineData(400, "PriorRequestNotComplete", DnsProviderStatus.RateLimited)]
    [InlineData(400, "InvalidInput", DnsProviderStatus.Unavailable)]
    public async Task A_write_is_sent_once(int status, string code, DnsProviderStatus expected)
    {
        using var zone = new FakeRoute53();
        zone.Intercept = request => Task.FromResult(request.Method == "POST" ? FakeRoute53.Error((HttpStatusCode)status, code) : null);
        Assert.Equal(expected, await Apply(zone, Add(Dmarc, null, "value")));
        Assert.Single(zone.Requests, x => x.Method == "POST");
    }

    [Theory]
    [InlineData(500, "InternalError", 3)]
    [InlineData(400, "Throttling", 1)]
    public async Task A_read_is_retried_only_for_a_passing_fault(int status, string code, int attempts)
    {
        using var zone = new FakeRoute53();
        zone.Intercept = _ => Task.FromResult<HttpResponseMessage?>(FakeRoute53.Error((HttpStatusCode)status, code));
        await zone.Provider.CheckAccessAsync(default);
        Assert.Equal(attempts, zone.Requests.Count);
    }

    [Fact]
    public async Task An_answer_that_declares_a_document_type_is_refused()
    {
        using var zone = new FakeRoute53();
        zone.Intercept = _ => Task.FromResult<HttpResponseMessage?>(FakeProviderHttp.Xml(HttpStatusCode.OK,
            "<?xml version=\"1.0\"?><!DOCTYPE r [<!ENTITY x \"example.test.\">]><GetHostedZoneResponse " +
            $"xmlns=\"{Ns}\"><HostedZone><Name>&x;</Name></HostedZone></GetHostedZoneResponse>"));
        Assert.Equal(DnsProviderStatus.Unavailable, (await zone.Provider.CheckAccessAsync(default)).Status);
    }
}
