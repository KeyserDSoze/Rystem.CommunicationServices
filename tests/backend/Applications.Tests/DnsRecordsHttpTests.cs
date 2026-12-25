using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

[Collection("DKIM signing")]
public sealed class DnsRecordsHttpTests : TransportFixture
{
    private const string Domains = "/api/admin/email/domains";
    private const string Name = "mail.rystem.com";
    private const string Include = "spf.platform.rystem.com";
    private readonly LoopbackDns server = new();
    private readonly Dictionary<string, LoopbackRecord[]> zone = new(StringComparer.Ordinal);
    private int failure = 3;

    public DnsRecordsHttpTests() => server.Answer = (name, type, _) =>
    {
        lock (zone)
            return zone.TryGetValue(name, out var records)
                ? new(records.Where(x => x.Type == type || x.Type == 5).ToArray())
                : new([], failure);
    };

    private void Publish(string name, params string[] values)
    {
        lock (zone) zone[name] = values.Select(x => LoopbackRecord.Txt(name, Split(x))).ToArray();
    }

    private static string[] Split(string value) =>
        value.Chunk(255).Select(x => new string(x)).ToArray();

    private WebApplicationFactory<Program> DnsHost(Dictionary<string, string?>? changes = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["EmailDns:ResolverAddress"] = "127.0.0.1",
            ["EmailDns:ResolverPort"] = server.Endpoint.Port.ToString(),
            ["EmailDkim:Enabled"] = "true",
            ["EmailDkim:WrappingKeyId"] = "dns-records-test-kek",
            ["EmailDkim:WrappingKeyBase64"] = Convert.ToBase64String(Enumerable.Range(1, 32).Select(x => (byte)x).ToArray()),
            ["MailPlatform:SpfInclude"] = Include
        };
        foreach (var (name, value) in changes ?? []) settings[name] = value;
        return Host(settings);
    }

    private static async Task<JsonElement> RegisterAsync(TestBrowser browser, string name = Name)
    {
        using var response = await browser.SendAsync(HttpMethod.Post, Domains, new { name });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string Dns(JsonElement domain) => $"{Domains}/{domain.GetProperty("id").GetGuid()}/dns";

    private async Task VerifyOwnershipAsync(TestBrowser browser, JsonElement domain)
    {
        Publish(domain.GetProperty("txtName").GetString()!, domain.GetProperty("txtValue").GetString()!);
        Assert.Equal(HttpStatusCode.OK, await browser.PostAsync($"{Domains}/{domain.GetProperty("id").GetGuid()}/verify", new { }));
    }

    private static async Task<Guid> CreateKeyAsync(TestBrowser browser, JsonElement domain)
    {
        using var response = await browser.SendAsync(HttpMethod.Post, $"{Domains}/{domain.GetProperty("id").GetGuid()}/dkim", new { });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static async Task SelectAsync(TestBrowser browser, string kind, long revision = 0, object? relay = null) =>
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(browser, Transport, Choice(kind, relay, revision))).Status);

    private static async Task<JsonElement> CheckAsync(TestBrowser browser, JsonElement domain)
    {
        var (status, body) = await SendAsync(browser, Dns(domain) + "/verify", new { });
        Assert.Equal(HttpStatusCode.OK, status);
        return body;
    }

    private static JsonElement Record(JsonElement view, string id) => view.GetProperty("records").EnumerateArray()
        .Single(x => x.GetProperty("id").GetString() == id || x.GetProperty("id").GetString()!.StartsWith(id + ":", StringComparison.Ordinal));

    private static string[] Ids(JsonElement view) => view.GetProperty("records").EnumerateArray()
        .Select(x => x.GetProperty("purpose").GetString()!).ToArray();

    private static (string?, string?) Status(JsonElement view, string id)
    {
        var check = Record(view, id).GetProperty("check");
        return (check.GetProperty("status").GetString(), check.GetProperty("reason").GetString());
    }

    private static string? Text(JsonElement element, string name) => element.GetProperty(name).GetString();

    [Fact]
    public async Task An_unverified_domain_is_asked_only_for_its_ownership_record_and_reading_it_queries_nothing()
    {
        await using var host = DnsHost();
        using var browser = await PlatformAsync(host);
        var domain = await RegisterAsync(browser);

        var view = await ReadAsync(browser, Dns(domain));
        Assert.Equal((Name, "rystem.com"), (Text(view, "domain"), Text(view, "zone")));
        Assert.False(view.GetProperty("verified").GetBoolean());
        Assert.Equal(["ownership"], Ids(view));
        var record = Record(view, "ownership");
        Assert.Equal(("_rystem-verification." + Name, "_rystem-verification.mail", "TXT", Text(domain, "txtValue"), "required"),
            (Text(record, "name"), Text(record, "relativeName"), Text(record, "type"), Text(record, "value"), Text(record, "requirement")));
        Assert.Equal(3600, record.GetProperty("ttl").GetInt32());
        Assert.Equal(JsonValueKind.Null, record.GetProperty("check").ValueKind);
        Assert.Equal(JsonValueKind.Null, view.GetProperty("checkedAt").ValueKind);
        Assert.Empty(server.Questions);
    }

    [Fact]
    public async Task With_direct_delivery_the_return_path_records_are_asked_and_checked_by_their_type()
    {
        await using var host = DnsHost();
        using var browser = await PlatformAsync(host);
        var domain = await RegisterAsync(browser);
        await VerifyOwnershipAsync(browser, domain);
        await ExecuteAsync("""
            UPDATE email_direct_settings SET enabled=true, bounce_host='mx.platform.rystem.com',
                spf_include='direct.platform.rystem.com';
            INSERT INTO email_transport_policies(tenant_id,allow_platform_relay,allow_tenant_relay,allow_direct,revision)
                SELECT id,true,true,true,1 FROM tenants
            """);
        await SelectAsync(browser, "direct");
        var bounce = "bounce." + Name;

        var view = await ReadAsync(browser, Dns(domain));
        Assert.Equal(("direct", "direct.platform.rystem.com"),
            (Text(view, "transport"), Text(view.GetProperty("spfInclude"), "value")));
        Assert.Equal(["ownership", "return_path", "spf", "dmarc"], Ids(view).Where(x => x != "dkim"));
        var mx = Record(view, "return_mx");
        Assert.Equal((bounce, "MX", "10 mx.platform.rystem.com", "required"),
            (Text(mx, "name"), Text(mx, "type"), Text(mx, "value"), Text(mx, "requirement")));
        Assert.Equal((bounce, "required"), (Text(Record(view, "spf"), "name"), Text(Record(view, "spf"), "requirement")));
        Assert.Equal("required", Text(Record(view, "dmarc"), "requirement"));

        view = await CheckAsync(browser, domain);
        Assert.Equal(("missing", "not_found"), Status(view, "return_mx"));
        lock (zone)
            zone[bounce] =
            [
                LoopbackRecord.Mx(bounce, 10, "mx.platform.rystem.com"),
                LoopbackRecord.Txt(bounce, "v=spf1 include:direct.platform.rystem.com -all")
            ];
        view = await CheckAsync(browser, domain);
        Assert.Equal("published", Status(view, "return_mx").Item1);
        Assert.Equal("published", Status(view, "spf").Item1);
    }

    [Fact]
    public async Task With_an_aligned_relay_the_return_path_records_are_asked_too()
    {
        await using var host = DnsHost();
        using var browser = await PlatformAsync(host);
        var domain = await RegisterAsync(browser);
        await VerifyOwnershipAsync(browser, domain);
        await ExecuteAsync("UPDATE email_direct_settings SET bounce_host='mx.platform.rystem.com'");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(browser, Transport,
            Choice("tenant_relay", Relay("smtp.example.com"), returnPathMode: "aligned"))).Status);

        var view = await ReadAsync(browser, Dns(domain));

        Assert.Equal(["ownership", "return_path", "spf", "dmarc"], Ids(view).Where(x => x != "dkim"));
        var mx = Record(view, "return_mx");
        Assert.Equal(("bounce." + Name, "10 mx.platform.rystem.com", "required"),
            (Text(mx, "name"), Text(mx, "value"), Text(mx, "requirement")));
        Assert.Equal(("bounce." + Name, "recommended"), (Text(Record(view, "spf"), "name"), Text(Record(view, "spf"), "requirement")));
    }

    [Fact]
    public async Task A_check_reports_what_is_published_without_recording_a_proof()
    {
        await using var host = DnsHost();
        using var browser = await PlatformAsync(host);
        var domain = await RegisterAsync(browser);
        var owner = Text(domain, "txtName")!;

        Assert.Equal(("missing", "not_found"), Status(await CheckAsync(browser, domain), "ownership"));
        Publish(owner, "rystem-verification=old", "unrelated=secret");
        var view = await CheckAsync(browser, domain);
        Assert.Equal(("different", "value_mismatch"), Status(view, "ownership"));
        Assert.Equal(["rystem-verification=old"], Record(view, "ownership").GetProperty("check").GetProperty("observed")
            .EnumerateArray().Select(x => x.GetString()!));
        Assert.DoesNotContain("unrelated=secret", view.GetRawText(), StringComparison.Ordinal);

        // The domain name typed twice, as DNS panels that append the zone produce it.
        lock (zone) zone.Clear();
        Publish(owner + ".rystem.com", Text(domain, "txtValue")!);
        Assert.Equal(("missing", "name_doubled"), Status(await CheckAsync(browser, domain), "ownership"));

        Publish(owner, Text(domain, "txtValue")!);
        view = await CheckAsync(browser, domain);
        Assert.Equal(("published", (string?)null), Status(view, "ownership"));
        Assert.InRange(view.GetProperty("checkedAt").GetDateTimeOffset(), DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.False(view.GetProperty("verified").GetBoolean());
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM email_domains WHERE claimed"));
    }

    [Fact]
    public async Task A_verified_domain_lists_dkim_spf_and_dmarc_and_never_proposes_a_second_spf_record()
    {
        await using var host = DnsHost();
        using var browser = await PlatformAsync(host);
        await SelectAsync(browser, "platform_relay");
        var domain = await RegisterAsync(browser);
        await VerifyOwnershipAsync(browser, domain);

        var view = await ReadAsync(browser, Dns(domain));
        Assert.Equal(["ownership", "spf", "dmarc"], Ids(view));
        Assert.Equal("none", Text(view, "dkim"));
        var key = await CreateKeyAsync(browser, domain);

        view = await ReadAsync(browser, Dns(domain));
        Assert.Equal(["ownership", "dkim", "spf", "dmarc"], Ids(view));
        Assert.Equal(("present", "platform_relay"), (Text(view, "dkim"), Text(view, "transport")));
        var spfInclude = view.GetProperty("spfInclude");
        Assert.Equal((Include, "platform", false), (Text(spfInclude, "value"), Text(spfInclude, "source"), spfInclude.GetProperty("editable").GetBoolean()));
        var dkim = Record(view, "dkim");
        Assert.Equal("s" + key.ToString("N") + "._domainkey." + Name, Text(dkim, "name"));
        Assert.StartsWith("v=DKIM1; k=rsa; h=sha256; p=", Text(dkim, "value"));
        var lifecycle = dkim.GetProperty("key");
        Assert.Equal((key, "pending", false), (lifecycle.GetProperty("id").GetGuid(), Text(lifecycle, "status"),
            lifecycle.GetProperty("publicationVerified").GetBoolean()));
        Assert.Equal(("v=spf1 include:" + Include + " ~all", "recommended"), (Text(Record(view, "spf"), "value"), Text(Record(view, "spf"), "requirement")));
        Assert.Equal((Name, "mail", "_dmarc." + Name, "v=DMARC1; p=none"), (Text(Record(view, "spf"), "name"),
            Text(Record(view, "spf"), "relativeName"), Text(Record(view, "dmarc"), "name"), Text(Record(view, "dmarc"), "value")));

        Publish(Text(dkim, "name")!, Text(dkim, "value")!);
        Publish(Name, "v=spf1 include:_spf.google.com ~all", "other-verification=1");
        Publish("_dmarc." + Name, "v=DMARC1; p=reject");
        view = await CheckAsync(browser, domain);
        Assert.Equal(("published", (string?)null), Status(view, "ownership"));
        Assert.Equal(("published", (string?)null), Status(view, "dkim"));
        Assert.Equal(("published", (string?)null), Status(view, "dmarc"));
        Assert.Equal(("different", "spf_include_missing"), Status(view, "spf"));
        Assert.Equal("v=spf1 include:_spf.google.com include:" + Include + " ~all",
            Text(Record(view, "spf").GetProperty("check"), "suggestedValue"));
        // The check reads; proofs are still recorded by the existing operations.
        Assert.False(Record(view, "dkim").GetProperty("key").GetProperty("publicationVerified").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, await browser.PostAsync($"{Domains}/{domain.GetProperty("id").GetGuid()}/dkim/{key}/verify", new { }));
        Assert.True(Record(await ReadAsync(browser, Dns(domain)), "dkim").GetProperty("key").GetProperty("publicationVerified").GetBoolean());
    }

    [Fact]
    public async Task A_tenant_relay_needs_its_include_entered_for_the_domain()
    {
        await using var host = DnsHost();
        using var browser = await PlatformAsync(host);
        var domain = await RegisterAsync(browser);
        await VerifyOwnershipAsync(browser, domain);
        var settings = Dns(domain) + "/settings";

        // Without a delivery method there is nothing to authorize, and nothing to save.
        var view = await ReadAsync(browser, Dns(domain));
        Assert.Equal(JsonValueKind.Null, view.GetProperty("transport").ValueKind);
        Assert.Equal(JsonValueKind.Null, Record(view, "spf").GetProperty("value").ValueKind);
        Assert.False(view.GetProperty("spfInclude").GetProperty("editable").GetBoolean());
        Assert.Equal(("not_configured", "not_configured"), Status(await CheckAsync(browser, domain), "spf"));
        Assert.Equal("conflict", await CodeAsync(browser, settings, new { spfInclude = "spf.provider.net" }, HttpStatusCode.Conflict));

        await SelectAsync(browser, "tenant_relay", 0, Relay());
        view = await ReadAsync(browser, Dns(domain));
        Assert.True(view.GetProperty("spfInclude").GetProperty("editable").GetBoolean());
        Assert.Equal(JsonValueKind.Null, Record(view, "spf").GetProperty("value").ValueKind);
        foreach (var invalid in new[] { "v=spf1 include:x.net -all", "no-dot", "two.net three.net" })
            Assert.Equal("invalid_request", await CodeAsync(browser, settings, new { spfInclude = invalid }, HttpStatusCode.BadRequest));

        var (status, saved) = await SendAsync(browser, settings, new { spfInclude = " include:SPF.Provider.net " });
        Assert.Equal(HttpStatusCode.OK, status);
        foreach (var answer in new[] { saved, await ReadAsync(browser, Dns(domain)) })
        {
            var include = answer.GetProperty("spfInclude");
            Assert.Equal(("spf.provider.net", "organization"), (Text(include, "value"), Text(include, "source")));
            Assert.Equal("v=spf1 include:spf.provider.net ~all", Text(Record(answer, "spf"), "value"));
        }
        Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM email_domain_audit WHERE action='domain.dns_settings_saved'"));

        // The include belongs to the relay it was entered for.
        await SelectAsync(browser, "tenant_relay", 1, Relay(host: "relay.example.net"));
        resolver.Records["relay.example.net"] = ["93.184.215.14"];
        view = await ReadAsync(browser, Dns(domain));
        Assert.Equal(JsonValueKind.Null, view.GetProperty("spfInclude").GetProperty("value").ValueKind);

        (status, saved) = await SendAsync(browser, settings, new { spfInclude = "spf.other.net" });
        Assert.Equal(HttpStatusCode.OK, status);
        (status, saved) = await SendAsync(browser, settings, new { spfInclude = (string?)null });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(JsonValueKind.Null, saved.GetProperty("spfInclude").GetProperty("value").ValueKind);
    }

    [Fact]
    public async Task Without_a_platform_include_the_spf_record_is_not_guessed()
    {
        await using var host = DnsHost(new() { ["MailPlatform:SpfInclude"] = null });
        using var browser = await PlatformAsync(host);
        await SelectAsync(browser, "platform_relay");
        var domain = await RegisterAsync(browser);
        await VerifyOwnershipAsync(browser, domain);
        Publish(Name, "v=spf1 mx -all");

        var view = await CheckAsync(browser, domain);
        Assert.Equal(("not_configured", "not_configured"), Status(view, "spf"));
        Assert.Equal(JsonValueKind.Null, Record(view, "spf").GetProperty("value").ValueKind);
        Assert.False(view.GetProperty("spfInclude").GetProperty("editable").GetBoolean());
    }

    [Theory]
    [InlineData("v=spf1 include:x.net -all")]
    [InlineData("localhost")]
    public void An_unusable_platform_include_stops_startup(string value)
    {
        using var host = DnsHost(new() { ["MailPlatform:SpfInclude"] = value });
        var failure = Assert.ThrowsAny<InvalidOperationException>(() => host.CreateClient());
        Assert.Contains("MailPlatform:SpfInclude", failure.Message);
    }

    [Theory]
    [InlineData(2, false, "unavailable")]
    [InlineData(3, true, "unavailable")]
    [InlineData(3, false, "missing")]
    public async Task A_failed_or_unauthenticated_answer_is_not_reported_as_absence(int rcode, bool require, string expected)
    {
        failure = rcode;
        await using var host = DnsHost(new() { ["EmailDns:RequireAuthenticatedData"] = require.ToString() });
        using var browser = await PlatformAsync(host);
        var domain = await RegisterAsync(browser);
        Assert.Equal(expected, Status(await CheckAsync(browser, domain), "ownership").Item1);
    }

    [Fact]
    public async Task Records_are_scoped_to_the_organization_and_changes_need_a_csrf_token()
    {
        await using var host = DnsHost();
        using var platform = await PlatformAsync(host);
        var domain = await RegisterAsync(platform);
        var (_, tenant) = await TenantAsync(host, platform, "Other organization");
        using var __ = tenant;
        using var anonymous = new TestBrowser(host, "203.0.113.9");

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.SendAsync(HttpMethod.Get, Dns(domain))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await tenant.SendAsync(HttpMethod.Get, Dns(domain))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, await tenant.PostAsync(Dns(domain) + "/verify", new { }));
        Assert.Equal(HttpStatusCode.NotFound, await tenant.PostAsync(Dns(domain) + "/settings", new { spfInclude = "spf.x.net" }));
        Assert.Empty(server.Questions);

        using var raw = Client(host);
        Assert.Equal(HttpStatusCode.OK, (await Login(raw, Replacement)).StatusCode);
        foreach (var path in new[] { Dns(domain) + "/verify", Dns(domain) + "/settings" })
        {
            using var response = await raw.PostAsJsonAsync(path, new { });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("csrf_invalid", await response.Content.ReadAsStringAsync());
        }

        Assert.Equal(HttpStatusCode.NoContent, await platform.PostAsync($"{Domains}/{domain.GetProperty("id").GetGuid()}/release", new { }));
        Assert.Equal(HttpStatusCode.NotFound, (await platform.SendAsync(HttpMethod.Get, Dns(domain))).StatusCode);
    }

    [Fact]
    public async Task A_check_spends_the_dns_budget_and_says_when_to_retry()
    {
        await using var host = DnsHost();
        using var browser = await PlatformAsync(host);
        var domain = await RegisterAsync(browser);

        for (var i = 0; i < 5; i++) await CheckAsync(browser, domain);
        using var refused = await browser.SendAsync(HttpMethod.Post, Dns(domain) + "/verify", new { });
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Equal("60", refused.Headers.RetryAfter?.ToString());
        Assert.Contains("throttled", await refused.Content.ReadAsStringAsync());
        // Reading the records costs nothing.
        await ReadAsync(browser, Dns(domain));
        Assert.Equal(10, server.Questions.Count(x => x.Name.StartsWith("_rystem-verification.", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_domain_that_changes_during_the_check_is_not_reported()
    {
        await using var host = DnsHost();
        using var browser = await PlatformAsync(host);
        var domain = await RegisterAsync(browser);
        var answer = server.Answer;
        server.Answer = (name, type, tcp) =>
        {
            using var db = new NpgsqlConnection(ScopedConnection);
            db.Open();
            using var command = new NpgsqlCommand("UPDATE email_domains SET enabled=false, verification_version=verification_version+1", db);
            command.ExecuteNonQuery();
            return answer(name, type, tcp);
        };

        Assert.Equal("version_conflict", await CodeAsync(browser, Dns(domain) + "/verify", new { }, HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task With_dkim_disabled_no_key_record_is_listed()
    {
        await using var host = DnsHost(new() { ["EmailDkim:Enabled"] = "false" });
        using var browser = await PlatformAsync(host);
        var domain = await RegisterAsync(browser);
        await VerifyOwnershipAsync(browser, domain);
        var view = await ReadAsync(browser, Dns(domain));
        Assert.Equal("disabled", Text(view, "dkim"));
        Assert.Equal(["ownership", "spf", "dmarc"], Ids(view));
    }

    [Fact]
    public async Task Upgrade_adds_tenant_scoped_settings_and_is_repeatable()
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await BuildSchemaAsync(db, 48);
        await using var source = NpgsqlDataSource.Create(ScopedConnection);
        await new PostgresAdministratorStore(source).MigrateAsync();
        await ExecuteAsync("DELETE FROM rystem_schema_migrations WHERE version>=49");
        await new PostgresAdministratorStore(source).MigrateAsync();
        Assert.True(PostgresAdministratorStore.SchemaVersion >= 49);
        Assert.Equal(true, await ScalarAsync($"SELECT relrowsecurity FROM pg_class WHERE oid='{schema}.email_dns_domain_settings'::regclass"));
        Assert.Contains("domain.dns_settings_saved", (string)(await ScalarAsync(
            $"SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conrelid='{schema}.email_domain_audit'::regclass AND conname='email_domain_audit_action_check'"))!);
    }
}
