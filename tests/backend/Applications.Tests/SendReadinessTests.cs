using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rystem.CommunicationServices.Applications.Email;
using Rystem.CommunicationServices.Business.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

[Collection("DKIM signing")]
public sealed class SendReadinessTests : PostgresHostFixture
{
    private const string Path = "/api/admin/email/readiness";
    private const string Domains = "/api/admin/email/domains";
    private const string Senders = "/api/admin/email/senders";
    private const string Groups = "/api/admin/email/sender-groups";
    private const string Keys = "/api/admin/email/api-keys";
    private const string PublicUrl = "https://mail.example.test";
    private static readonly string[] Codes = ["domain_verified", "dns_proof", "dkim_active", "sender_enabled", "api_key",
        "transport", "queue", "retention", "public_api", "test_message"];
    private readonly Records dns = new();

    [Fact]
    public async Task Each_prerequisite_changes_the_answer_until_the_organization_is_ready()
    {
        await using var host = Host();
        using var browser = await SignedInAsync(host);

        var readiness = await ReadAsync(browser);
        Assert.Equal("blocked", readiness.State);
        Assert.Equal(Codes, readiness.Order);
        AssertChecks(readiness, "blocked:no_domain", "blocked:waiting", "blocked:waiting", "blocked:waiting", "blocked:waiting",
            "blocked:no_transport", "ok", "ok", "ok", "attention:none_recent");

        var domain = await CreatedAsync(browser, Domains, new { name = "ready.rystem.com" });
        var domainId = domain.GetProperty("id").GetGuid();
        Assert.Equal("blocked:not_verified", (await ReadAsync(browser))["domain_verified"]);

        await VerifyAsync(browser, domain);
        readiness = await ReadAsync(browser);
        Assert.Equal(("ok", "ok", "blocked:no_key"), (readiness["domain_verified"], readiness["dns_proof"], readiness["dkim_active"]));

        await DkimAsync(browser, domainId);
        readiness = await ReadAsync(browser);
        Assert.Equal(("ok", "blocked:no_sender", "blocked:waiting"), (readiness["dkim_active"], readiness["sender_enabled"], readiness["api_key"]));

        var sender = (await CreatedAsync(browser, Senders, new { domainId, address = "ops@ready.rystem.com" })).GetProperty("id").GetGuid();
        readiness = await ReadAsync(browser);
        Assert.Equal(("ok", "blocked:no_key"), (readiness["sender_enabled"], readiness["api_key"]));
        Assert.Equal((sender, "ops@ready.rystem.com"), (readiness.Sender, readiness.From));

        await IssueAsync(browser, "sender", sender);
        readiness = await ReadAsync(browser);
        // Nothing is accepted for sending before a delivery method is chosen.
        Assert.Equal(("blocked", "ok", "blocked:no_transport"), (readiness.State, readiness["api_key"], readiness["transport"]));

        await SelectPlatformRelayAsync(browser);
        readiness = await ReadAsync(browser);
        Assert.Equal(("attention", "ok", "attention:none_recent"), (readiness.State, readiness["transport"], readiness["test_message"]));

        await OutboxAsync("sent", 1, "clock_timestamp() - interval '8 days'");
        Assert.Equal("attention:none_recent", (await ReadAsync(browser))["test_message"]);
        await OutboxAsync("sent", 1, "clock_timestamp()");
        readiness = await ReadAsync(browser);
        Assert.Equal("ready", readiness.State);
        AssertChecks(readiness, "ok", "ok", "ok", "ok", "ok", "ok", "ok", "ok", "ok", "ok");
        Assert.Equal((PublicUrl, sender, "ops@ready.rystem.com"), (readiness.Url, readiness.Sender, readiness.From));
    }

    [Fact]
    public async Task Lapsing_and_lost_proofs_are_reported_with_the_time()
    {
        await using var host = Host();
        using var browser = await SignedInAsync(host);
        await ReadyAsync(browser, "ready.rystem.com");
        Assert.Equal("ready", (await ReadAsync(browser)).State);

        await ExecuteAsync("UPDATE email_domains SET verified_until = clock_timestamp() + interval '10 hours'");
        var readiness = await ReadAsync(browser);
        Assert.Equal(("attention", "attention:expiring"), (readiness.State, readiness["dns_proof"]));
        Assert.InRange(readiness.Until("dns_proof")!.Value - DateTimeOffset.UtcNow, TimeSpan.FromHours(9), TimeSpan.FromHours(11));

        // A second domain lapses while the first keeps working.
        await ExecuteAsync("UPDATE email_domains SET verified_until = clock_timestamp() + interval '20 hours'");
        var second = await CreatedAsync(browser, Domains, new { name = "second.rystem.com" });
        Assert.Equal("ok", (await ReadAsync(browser))["dns_proof"]);
        await VerifyAsync(browser, second);
        await ExecuteAsync("UPDATE email_domains SET verified_until = clock_timestamp() - interval '1 minute' WHERE name='second.rystem.com'");
        Assert.Equal("attention:expired", (await ReadAsync(browser))["dns_proof"]);

        await ExecuteAsync("UPDATE email_dkim_keys SET publication_verified_until = clock_timestamp() + interval '2 hours'");
        readiness = await ReadAsync(browser);
        Assert.Equal("attention:expiring", readiness["dkim_active"]);
        Assert.NotNull(readiness.Until("dkim_active"));
        await ExecuteAsync("UPDATE email_dkim_keys SET publication_verified_until = NULL, publication_domain_version = NULL");
        readiness = await ReadAsync(browser);
        Assert.Equal(("blocked", "blocked:no_key", "blocked:waiting"), (readiness.State, readiness["dkim_active"], readiness["sender_enabled"]));

        // A refresh that no longer finds the record removes the proof altogether.
        foreach (var lapsed in new[] { "clock_timestamp() - interval '1 minute'", "NULL" })
        {
            await ExecuteAsync($"UPDATE email_domains SET verified_until = {lapsed}");
            readiness = await ReadAsync(browser);
            AssertChecks(readiness, "blocked:not_verified", "blocked:expired", "blocked:waiting", "blocked:waiting", "blocked:waiting",
                "ok", "ok", "ok", "ok", "ok");
        }
    }

    [Fact]
    public async Task Senders_keys_queue_and_retention_are_checked()
    {
        await using var host = Host();
        using var browser = await SignedInAsync(host);
        var sender = await ReadyAsync(browser, "ready.rystem.com");

        await ExecuteAsync("UPDATE email_senders SET enabled=false");
        var readiness = await ReadAsync(browser);
        Assert.Equal(("blocked:no_sender", "blocked:waiting"), (readiness["sender_enabled"], readiness["api_key"]));
        Assert.Equal((null, null), (readiness.Sender, readiness.From));
        await ExecuteAsync("UPDATE email_senders SET enabled=true");

        await ExecuteAsync("UPDATE email_api_keys SET revoked_at=clock_timestamp()");
        Assert.Equal("blocked:no_key", (await ReadAsync(browser))["api_key"]);
        // A grant through an enabled group that holds the sender is usable too.
        var group = (await CreatedAsync(browser, Groups, new { name = "Operations" })).GetProperty("id").GetGuid();
        await IssueAsync(browser, "group", group);
        Assert.Equal("blocked:no_key", (await ReadAsync(browser))["api_key"]);
        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync(HttpMethod.Post, $"{Groups}/{group}/members/{sender}",
            new { included = true, expectedVersion = 0 })).StatusCode);
        Assert.Equal("ok", (await ReadAsync(browser))["api_key"]);
        await ExecuteAsync("UPDATE email_sender_groups SET enabled=false");
        Assert.Equal("blocked:no_key", (await ReadAsync(browser))["api_key"]);
        await ExecuteAsync("UPDATE email_sender_groups SET enabled=true");
        await ExecuteAsync("UPDATE email_api_keys SET created_at=created_at - interval '40 days', expires_at=clock_timestamp() - interval '1 second' WHERE revoked_at IS NULL");
        Assert.Equal("blocked:no_key", (await ReadAsync(browser))["api_key"]);
        await ExecuteAsync("UPDATE email_api_keys SET revoked_at=NULL, expires_at=clock_timestamp() + interval '1 day'");

        // The queue is filled below far beyond what an organization may send (015).
        await ExecuteAsync("UPDATE email_sending_controls SET per_hour=1000000, per_day=10000000");
        await OutboxAsync("pending", 1, "clock_timestamp()");
        Assert.Equal("ok", (await ReadAsync(browser))["queue"]);
        await ExecuteAsync("UPDATE email_outbox SET created_at=clock_timestamp() - interval '6 minutes' WHERE state='pending'");
        Assert.Equal("attention:delayed", (await ReadAsync(browser))["queue"]);
        await ExecuteAsync("INSERT INTO email_bounce_holds(tenant_id) SELECT id FROM tenants");
        readiness = await ReadAsync(browser);
        Assert.Equal(("blocked", "blocked:bounce_hold"), (readiness.State, readiness["queue"]));
        await ExecuteAsync("DELETE FROM email_bounce_holds");
        await OutboxAsync("pending", 9999, "clock_timestamp()");
        Assert.Equal("blocked:full", (await ReadAsync(browser))["queue"]);
        await ExecuteAsync("DELETE FROM email_outbox");

        await OutboxAsync("sent", 1, "clock_timestamp() - interval '32 days'");
        Assert.Equal("attention:overdue", (await ReadAsync(browser))["retention"]);
        await ExecuteAsync("UPDATE email_outbox SET payload_purged_at=clock_timestamp(), recipients=NULL, subject=NULL, text_body=NULL");
        Assert.Equal("ok", (await ReadAsync(browser))["retention"]);
    }

    [Fact]
    public async Task A_delivery_method_that_the_platform_no_longer_allows_blocks_sending()
    {
        await using var host = Host();
        using var browser = await SignedInAsync(host);
        await ReadyAsync(browser, "ready.rystem.com");

        await ExecuteAsync("INSERT INTO email_transport_policies(tenant_id,allow_platform_relay,revision) SELECT id,false,1 FROM tenants");
        var readiness = await ReadAsync(browser);
        Assert.Equal(("blocked", "blocked:transport_not_allowed"), (readiness.State, readiness["transport"]));

        // Allowed for the organization, but the platform has not turned direct delivery on.
        await ExecuteAsync("UPDATE email_transport_policies SET allow_platform_relay=true, allow_direct=true");
        await ExecuteAsync("UPDATE email_transport_configurations SET selected_kind=3");
        Assert.Equal("blocked:transport_not_allowed", (await ReadAsync(browser))["transport"]);

        // Turned on, it still sends nothing until a sender domain has the records direct delivery requires.
        await ExecuteAsync("UPDATE email_direct_settings SET enabled=true");
        Assert.Equal("blocked:sender_domain_not_ready", (await ReadAsync(browser))["transport"]);
        await ExecuteAsync("""
            INSERT INTO email_sender_readiness(tenant_id,domain_id,checked_at,checks_revision)
                SELECT d.tenant_id,d.id,clock_timestamp(),s.checks_revision FROM email_domains d, email_direct_settings s
            """);
        Assert.Equal("ok", (await ReadAsync(browser))["transport"]);
    }

    [Fact]
    public async Task Configuration_of_the_host_is_part_of_the_answer()
    {
        await using var complete = Host();
        using var owner = await SignedInAsync(complete);
        await ReadyAsync(owner, "ready.rystem.com");

        await using var reduced = Host(new()
        {
            ["Portal:PublicApiBaseUrl"] = null, ["EmailOutbox:RetentionEnabled"] = "false",
            ["EmailDns:RefreshEnabled"] = "false", ["EmailDkim:Enabled"] = "false"
        });
        using var browser = await SignedInAsync(reduced, Replacement);
        var readiness = await ReadAsync(browser);
        Assert.Equal(("blocked:disabled", "attention:refresh_disabled", "attention:disabled", "attention:no_url"),
            (readiness["dkim_active"], readiness["dns_proof"], readiness["retention"], readiness["public_api"]));
        // It says when sending will stop.
        Assert.InRange(readiness.Until("dns_proof")!.Value - DateTimeOffset.UtcNow, TimeSpan.FromHours(23), TimeSpan.FromHours(25));
        Assert.Null(readiness.Url);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("Combined", true)]
    [InlineData("Administration", false)]
    public void Only_a_host_that_runs_the_workers_reports_them_as_disabled(string? profile, bool disabled)
    {
        // A split profile is required to leave these off; only the data says whether they run elsewhere.
        var settings = ReadinessConfiguration.Create(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["HostRuntime:Profile"] = profile, ["EmailOutbox:RetentionEnabled"] = "false", ["EmailDns:RefreshEnabled"] = "false"
        }).Build());
        Assert.Equal((disabled, disabled), (settings.RetentionDisabled, settings.RefreshDisabled));
    }

    [Theory]
    [InlineData("http://mail.example.test")]
    [InlineData("https://user@mail.example.test")]
    [InlineData("https://mail.example.test/?q=1")]
    [InlineData("https://mail.example.test/#part")]
    [InlineData("/api")]
    public async Task An_unusable_public_address_stops_startup(string url)
    {
        await using var host = Host(new() { ["Portal:PublicApiBaseUrl"] = url });
        var failure = Assert.ThrowsAny<InvalidOperationException>(() => host.CreateClient());
        Assert.Contains("Portal:PublicApiBaseUrl", failure.Message);
    }

    [Fact]
    public async Task The_answer_is_about_the_own_organization_only()
    {
        await using var host = Host();
        using var platform = await SignedInAsync(host);
        await ReadyAsync(platform, "ready.rystem.com");
        using var provisioned = await platform.SendAsync(HttpMethod.Post, "/api/admin/organizations",
            new { name = "Other", username = "admin", initialPassword = "tenant-temporary-password-1" });
        var otherId = (await provisioned.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        using var anonymous = new TestBrowser(host, "203.0.113.9");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.SendAsync(HttpMethod.Get, Path)).StatusCode);
        using var other = new TestBrowser(host, "198.51.100.20");
        Assert.Equal(HttpStatusCode.OK, await other.SignInAsync("tenant-temporary-password-1", "admin", otherId));
        Assert.Equal(HttpStatusCode.Forbidden, (await other.SendAsync(HttpMethod.Get, Path)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, await other.PostAsync("/api/admin/auth/password",
            new { oldPassword = "tenant-temporary-password-1", newPassword = "tenant-replacement-password-1" }));
        Assert.Equal(HttpStatusCode.OK, await other.SignInAsync("tenant-replacement-password-1", "admin", otherId));
        var readiness = await ReadAsync(other);
        Assert.Equal(("blocked:no_domain", "attention:none_recent"), (readiness["domain_verified"], readiness["test_message"]));
        Assert.Null(readiness.Sender);

        // The function itself answers only for the current tenant scope and a current administrator, and only to a grantee.
        var actor = (string)(await ScalarAsync($"SELECT id || ',' || version FROM administrators WHERE tenant_id='{otherId}'"))!;
        var (admin, version) = (actor.Split(',')[0], actor.Split(',')[1]);
        async Task<long> Rows(Guid scope, Guid tenant, string currentVersion) => (long)(await ScalarAsync(
            $"SELECT set_config('rystem.tenant_id','{scope}',false); SELECT count(*) FROM rystem_readiness('{tenant}','{admin}',{currentVersion})", last: true))!;
        Assert.Equal(1L, await Rows(otherId, otherId, version));
        Assert.Equal(0L, await Rows(Guid.NewGuid(), otherId, version));
        Assert.Equal(0L, await Rows(otherId, otherId, version + "0"));
        Assert.Equal(1L, await ScalarAsync($"""
            SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
            WHERE n.nspname='{schema}' AND p.proname='rystem_readiness' AND p.prosecdef
                AND p.proacl IS NOT NULL AND NOT EXISTS (SELECT 1 FROM aclexplode(p.proacl) a WHERE a.grantee<>p.proowner)
            """));
    }

    private sealed record Readiness(string State, string? Url, Guid? Sender, string? From, JsonElement[] Checks)
    {
        public string[] Order => Checks.Select(x => x.GetProperty("code").GetString()!).ToArray();
        public string this[string code]
        {
            get
            {
                var check = Checks.Single(x => x.GetProperty("code").GetString() == code);
                var reason = check.GetProperty("reason").GetString();
                return check.GetProperty("state").GetString() + (reason is null ? "" : ":" + reason);
            }
        }
        public DateTimeOffset? Until(string code)
        {
            var value = Checks.Single(x => x.GetProperty("code").GetString() == code).GetProperty("until");
            return value.ValueKind == JsonValueKind.Null ? null : value.GetDateTimeOffset();
        }
    }

    private static void AssertChecks(Readiness readiness, params string[] expected) =>
        Assert.Equal(Codes.Zip(expected, (code, state) => code + "=" + state), Codes.Select(code => code + "=" + readiness[code]));

    private static async Task<Readiness> ReadAsync(TestBrowser browser)
    {
        using var response = await browser.SendAsync(HttpMethod.Get, Path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var sender = body.GetProperty("exampleSenderId");
        return new(body.GetProperty("state").GetString()!, body.GetProperty("publicApiBaseUrl").GetString(),
            sender.ValueKind == JsonValueKind.Null ? null : sender.GetGuid(),
            body.GetProperty("exampleFrom").GetString(), [.. body.GetProperty("checks").EnumerateArray()]);
    }

    private WebApplicationFactory<Program> Host(Dictionary<string, string?>? changes = null) =>
        MakeFactory(Initial).WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services => services.AddSingleton<IDomainDns>(dns));
            var settings = new Dictionary<string, string?>
            {
                ["Portal:PublicApiBaseUrl"] = PublicUrl + "/",
                ["EmailDkim:Enabled"] = "true",
                ["EmailDkim:WrappingKeyId"] = "readiness-test-kek",
                ["EmailDkim:WrappingKeyBase64"] = Convert.ToBase64String(Enumerable.Range(1, 32).Select(x => (byte)x).ToArray())
            };
            foreach (var (name, value) in changes ?? []) settings[name] = value;
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
        });

    private static async Task<TestBrowser> SignedInAsync(WebApplicationFactory<Program> host, string? password = null)
    {
        var browser = new TestBrowser(host, "198.51.100.10");
        if (password is null)
        {
            Assert.Equal(HttpStatusCode.OK, await browser.SignInAsync(Initial));
            Assert.Equal(HttpStatusCode.NoContent, await browser.PostAsync("/api/admin/auth/password",
                new { oldPassword = Initial, newPassword = Replacement }));
        }
        Assert.Equal(HttpStatusCode.OK, await browser.SignInAsync(Replacement));
        return browser;
    }

    /// <summary>Everything a message needs, including one accepted by the transport. Returns the sender.</summary>
    private async Task<Guid> ReadyAsync(TestBrowser browser, string name)
    {
        var domain = await CreatedAsync(browser, Domains, new { name });
        var domainId = domain.GetProperty("id").GetGuid();
        await VerifyAsync(browser, domain);
        await DkimAsync(browser, domainId);
        var sender = (await CreatedAsync(browser, Senders, new { domainId, address = "ops@" + name })).GetProperty("id").GetGuid();
        await IssueAsync(browser, "sender", sender);
        await SelectPlatformRelayAsync(browser);
        await OutboxAsync("sent", 1, "clock_timestamp()");
        return sender;
    }

    private static async Task SelectPlatformRelayAsync(TestBrowser browser)
    {
        using var response = await browser.SendAsync(HttpMethod.Post, "/api/admin/email/transport",
            new { selected = "platform_relay", retryWindowHours = 120, returnPathMode = "sender", expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task VerifyAsync(TestBrowser browser, JsonElement domain)
    {
        dns.Values[domain.GetProperty("txtName").GetString()!] = [domain.GetProperty("txtValue").GetString()!];
        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync(HttpMethod.Post,
            $"{Domains}/{domain.GetProperty("id").GetGuid()}/verify", new { })).StatusCode);
    }

    private async Task DkimAsync(TestBrowser browser, Guid domainId)
    {
        await CreatedAsync(browser, $"{Domains}/{domainId}/dkim", new { });
        using var response = await browser.SendAsync(HttpMethod.Get, $"{Domains}/{domainId}/dkim");
        var key = (await response.Content.ReadFromJsonAsync<JsonElement>())[0];
        var id = key.GetProperty("id").GetGuid();
        dns.Values[key.GetProperty("txtName").GetString()!] = [key.GetProperty("txtValue").GetString()!];
        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync(HttpMethod.Post, $"{Domains}/{domainId}/dkim/{id}/verify", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await browser.SendAsync(HttpMethod.Post,
            $"{Domains}/{domainId}/dkim/{id}/activate", new { expectedActiveKeyId = (Guid?)null })).StatusCode);
    }

    private static Task<JsonElement> IssueAsync(TestBrowser browser, string target, Guid id) =>
        CreatedAsync(browser, Keys, new { name = "Integration " + target, lifetimeDays = 30, grants = new[] { new { action = "email.send", target, targetId = id } } });

    private static async Task<JsonElement> CreatedAsync(TestBrowser browser, string path, object body)
    {
        using var response = await browser.SendAsync(HttpMethod.Post, path, body);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    /// <summary>Messages of the first sender in the given state, as workers would have left them.</summary>
    private Task OutboxAsync(string state, int count, string completedOrCreated) => ExecuteAsync($"""
        INSERT INTO email_outbox(tenant_id,id,key_id,sender_id,domain_id,sender_address,domain_name,tenant_version,
            sender_version,domain_version,idempotency_key,fingerprint,recipients,subject,text_body,state,completed_at)
        SELECT s.tenant_id,gen_random_uuid(),(SELECT id FROM email_api_keys LIMIT 1),s.id,s.domain_id,s.address,d.name,
            0,0,0,i.key,sha256(convert_to(i.key,'UTF8')),ARRAY['first@example.org'],'Subject','Body','{state}',
            {(state == "sent" ? completedOrCreated : "NULL")}
        FROM (SELECT * FROM email_senders ORDER BY address LIMIT 1) s
        JOIN email_domains d ON d.id=s.domain_id
        CROSS JOIN (SELECT '{state}-' || gen_random_uuid() AS key FROM generate_series(1,{count})) i
        """);

    private async Task ExecuteAsync(string sql)
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<object?> ScalarAsync(string sql, bool last = false)
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        await using var reader = await command.ExecuteReaderAsync();
        if (last) await reader.NextResultAsync();
        return await reader.ReadAsync() ? reader.GetValue(0) : null;
    }

    private sealed class Records : IDomainDns
    {
        public Dictionary<string, string[]> Values { get; } = new(StringComparer.Ordinal);
        public Task<IReadOnlyList<string>?> ReadTxtAsync(string name, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>?>(Values.TryGetValue(name, out var values) ? values : []);
    }
}
