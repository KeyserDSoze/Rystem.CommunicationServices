using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.MailHost.Delivery;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests;

/// <summary>The delivery role as a process: its settings, its database roles, the checks and deliveries it runs by
/// itself, and how it stops.</summary>
[Collection("DKIM signing")]
public sealed class DeliveryHostTests : IAsyncLifetime
{
    private const string Public = "93.184.215.14";
    private readonly string schema = "test_" + Guid.NewGuid().ToString("N");
    private readonly string connection = Environment.GetEnvironmentVariable("TEST_POSTGRES")
        ?? "Host=localhost;Port=5432;Database=rystem_test;Username=rystem;Password=rystem_test";
    private string Scoped => new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString;

    public Task InitializeAsync() => ExecuteAsync($"CREATE SCHEMA {schema}");

    public async Task DisposeAsync()
    {
        await using (var scoped = new NpgsqlConnection(Scoped)) NpgsqlConnection.ClearPool(scoped);
        await ExecuteAsync($"DROP SCHEMA IF EXISTS {schema} CASCADE");
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class Environment_(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "MailHost";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private static DeliveryOptions Read(string environment, params (string, string?)[] values) =>
        DeliveryOptions.Read(new ConfigurationBuilder().AddInMemoryCollection(
            values.Select(x => KeyValuePair.Create(x.Item1, x.Item2))).Build(), new Environment_(environment));

    private static (string, string?)[] Direct(params (string, string?)[] more) =>
    [
        ("MailHost:Role", "delivery"), ("EmailDelivery:Enabled", "true"), ("EmailDelivery:NodeName", "node-1"),
        ("EmailDelivery:LocalAddresses", "203.0.113.5, 2001:db8::5"), .. more
    ];

    [Fact]
    public void Delivery_is_off_until_enabled_and_direct_by_default()
    {
        var off = Read("Production", ("MailHost:Role", "delivery"));
        Assert.False(off.Enabled);

        var on = Read("Production", Direct(("EmailDelivery:EgressCheckUrl", "https://echo.example/ip")));
        Assert.True(on.Enabled);
        Assert.Equal([TransportKind.Direct], on.Kinds);
        Assert.Equal([IPAddress.Parse("203.0.113.5"), IPAddress.Parse("2001:db8::5")], on.LocalAddresses);
        Assert.Equal(("node-1", 25, false, 4), (on.NodeName, on.Port, on.Lab, on.MaxConcurrency));
    }

    [Theory]
    [InlineData("MailHost:Role", null)]
    [InlineData("MailHost:Role", "inbound")]
    [InlineData("EmailDelivery:Kinds", "direct,pigeon")]
    [InlineData("EmailDelivery:LocalAddresses", null)]
    [InlineData("EmailDelivery:LocalAddresses", "mail.example")]
    [InlineData("EmailDelivery:LocalAddresses", "0.0.0.0")]
    [InlineData("EmailDelivery:NodeName", "Not A Node")]
    [InlineData("EmailDelivery:MaxConcurrency", "0")]
    [InlineData("EmailDelivery:PerOrganizationConcurrency", "0")]
    [InlineData("EmailDelivery:PerOrganizationConcurrency", "5")]
    [InlineData("EmailDelivery:EgressCheckUrl", "http://echo.example/ip")]
    [InlineData("EmailDelivery:LabAllowPrivateDestinations", "true")]
    [InlineData("EmailDelivery:LabPort", "2525")]
    public void A_wrong_or_unsafe_setting_stops_the_host(string key, string? value)
    {
        var values = Direct().Where(x => x.Item1 != key).Append((key, value)).ToArray();
        Assert.Throws<InvalidOperationException>(() => Read("Production", values));
    }

    [Fact]
    public void The_lab_settings_work_only_in_test_and_development()
    {
        var lab = Read("Testing", Direct(("EmailDelivery:LabAllowPrivateDestinations", "true"),
            ("EmailDelivery:LabPort", "2525"), ("EmailDelivery:EgressCheckUrl", "http://echo.test/ip")));
        Assert.Equal((2525, true), (lab.Port, lab.Lab));
    }

    /// <summary>The lab organization, and everything outside it that a delivery host talks to.</summary>
    private sealed class World(DirectLab direct, FakeSmtpPeer peer, WebApplication echo, FakeDns dns) : IAsyncDisposable
    {
        public string OtherEgressUrl => echo.Urls.Single() + "/other";
        public DirectLab Direct => direct;
        public DeliveryLab Lab => direct.Lab;
        public FakeSmtpPeer Peer => peer;
        public FakeDns Dns => dns;

        public WebApplicationFactory<Program> Host(bool enabled = true, string kinds = "direct",
            params (string Key, string? Value)[] changes) =>
            new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                foreach (var (key, value) in new Dictionary<string, string?>
                {
                    ["MailHost:Role"] = "delivery",
                    ["EmailDelivery:Enabled"] = enabled ? "true" : "false",
                    ["EmailDelivery:NodeName"] = "node-1",
                    ["EmailDelivery:Kinds"] = kinds,
                    ["EmailDelivery:CredentialKeyId"] = "relay-test-v1",
                    ["EmailDelivery:CredentialKey"] = Convert.ToBase64String(Enumerable.Range(64, 32).Select(x => (byte)x).ToArray()),
                    ["EmailDelivery:LocalAddresses"] = "127.0.0.1",
                    ["EmailDelivery:EgressCheckUrl"] = echo.Urls.Single() + "/ip",
                    ["EmailDelivery:LabAllowPrivateDestinations"] = "true",
                    ["EmailDelivery:LabPort"] = peer.Port.ToString(),
                    ["EmailDkim:Enabled"] = "true",
                    ["EmailDkim:WrappingKeyId"] = "synthetic",
                    ["EmailDkim:WrappingKeyBase64"] = Convert.ToBase64String(direct.Lab.WrappingKey),
                    ["ConnectionStrings:PostgresDelivery"] = direct.HostConnection,
                    ["ConnectionStrings:PostgresDkimSigning"] = direct.Lab.SigningConnection
                }.Concat(changes.Select(x => KeyValuePair.Create(x.Key, x.Value)))
                    .GroupBy(x => x.Key).Select(x => x.Last()))
                    builder.UseSetting(key, value);
                builder.ConfigureTestServices(services => services.AddSingleton<IDnsLookup>(dns).AddSingleton(peer.Trust));
            });

        public async ValueTask DisposeAsync()
        {
            await direct.DisposeAsync();
            await peer.DisposeAsync();
            await echo.DisposeAsync();
        }
    }

    private async Task<World> WorldAsync()
    {
        var direct = await DirectLab.CreateAsync(Scoped, schema, checkedAddress: false);
        await direct.Lab.ExecuteAsync($"""
            UPDATE email_direct_addresses SET local_address='127.0.0.1', public_address='{Public}',
                checks_revision=checks_revision+1;
            UPDATE email_direct_settings SET probe_domains=ARRAY['probe.test'], blocklists=ARRAY['bl.test']
            """);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var echo = builder.Build();
        echo.MapGet("/ip", () => Public);
        echo.MapGet("/other", () => "93.184.215.99");
        await echo.StartAsync();
        var dns = new FakeDns()
            .Mx("probe.test", 10, "localhost").A("localhost", "127.0.0.1")
            .Ptr("14.215.184.93.in-addr.arpa", DirectLab.Ehlo).A(DirectLab.Ehlo, Public)
            .A("mx.platform.test", "127.0.0.1").Txt("spf.platform.test", $"v=spf1 ip4:{Public} -all")
            .Mx("example.org", 10, "localhost").Mx("example.net", 10, "localhost");
        return new(direct, new FakeSmtpPeer(), echo, dns);
    }

    private static async Task UntilAsync(Func<Task<bool>> done)
    {
        var watch = Stopwatch.StartNew();
        while (!await done())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(40), "The expected state was not reached in time.");
            await Task.Delay(100);
        }
    }

    private static Task<bool> PassedAsync(World world) => world.Lab.ScalarAsync<bool>(
        "SELECT EXISTS (SELECT 1 FROM email_delivery_preflights WHERE passed)");

    private static Task<string> UnitsAsync(World world) => world.Lab.ScalarAsync<string>(
        "SELECT string_agg(concat_ws(':',state,attempts,reason),' ' ORDER BY state) FROM email_outbox_deliveries");

    [Fact]
    public async Task The_host_checks_its_address_and_then_delivers_what_is_queued()
    {
        await using var world = await WorldAsync();
        await world.Lab.EnqueueAsync("one", "first@example.org", "second@example.org", "third@example.net");
        await using var host = world.Host();
        using var client = host.CreateClient();

        await UntilAsync(() => PassedAsync(world));
        await UntilAsync(async () => (await UnitsAsync(world)) == "accepted:1 accepted:1 accepted:1");

        Assert.Equal(3, world.Peer.Messages.Count);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/health")).StatusCode);
    }

    [Fact]
    public async Task An_address_that_fails_a_check_delivers_nothing()
    {
        await using var world = await WorldAsync();
        world.Dns.Remove("14.215.184.93.in-addr.arpa", Domains.Mail.Dns.DnsRecordType.Ptr);
        await world.Lab.EnqueueAsync("held", "first@example.org");
        await using var host = world.Host();
        using var client = host.CreateClient();

        await UntilAsync(() => world.Lab.ScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM email_delivery_preflights WHERE checked_at IS NOT NULL AND NOT passed)"));
        await UntilAsync(async () => (await UnitsAsync(world)) == "pending:0:no_sending_address");

        Assert.Empty(world.Peer.Messages);
    }

    [Fact]
    public async Task A_slow_relay_of_one_organization_leaves_a_worker_for_the_others()
    {
        await using var world = await WorldAsync();
        await using var slow = new FakeSmtpPeer { Stall = PeerDrop.FinalReply };
        await world.Lab.SaveTenantRelayAsync(slow.Port);
        await world.Lab.SavePlatformRelayAsync(world.Peer.Port);
        var other = await world.Lab.AddOrganizationAsync("other.test");
        for (var i = 0; i < 6; i++) await world.Lab.EnqueueAsync("slow-" + i, $"person{i}@example.org");
        await using var host = world.Host(true, "platform_relay,tenant_relay", ("EmailDelivery:DrainSeconds", "1"));
        using var client = host.CreateClient();
        // Three of the four workers of the host: its share.
        await UntilAsync(() => Task.FromResult(slow.Messages.Count >= 3));

        await other.EnqueueAsync("quick", "someone@example.net");
        await UntilAsync(() => Task.FromResult(world.Peer.Messages.Count == 1));
        await Task.Delay(TimeSpan.FromSeconds(5));

        Assert.Equal(3, slow.Messages.Count);
    }

    [Fact]
    public async Task Once_the_host_stops_the_workers_waiting_to_claim_claim_nothing()
    {
        await using var world = await WorldAsync();
        await world.Lab.SaveTenantRelayAsync(world.Peer.Port);
        for (var i = 0; i < 3; i++) await world.Lab.EnqueueAsync("stop-" + i, $"person{i}@example.org");
        // The first claim waits on this lock, and the other workers wait for their turn behind it.
        await using var database = new NpgsqlConnection(Scoped);
        await database.OpenAsync();
        await using var block = await database.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand("LOCK TABLE email_outbox_deliveries IN EXCLUSIVE MODE", database, block))
            await command.ExecuteNonQueryAsync();
        await using var host = world.Host(kinds: "tenant_relay");
        using var client = host.CreateClient();
        await UntilAsync(async () => await world.Lab.ScalarAsync<long>("SELECT count(*) FROM pg_stat_activity " +
            "WHERE wait_event_type = 'Lock' AND query LIKE '%rystem_delivery_claim%'") == 1);
        await Task.Delay(500);

        var stopping = host.Services.GetServices<IHostedService>().OfType<DeliveryHostedService>().Single()
            .StopAsync(CancellationToken.None);
        await Task.Delay(500);
        await block.CommitAsync();
        await stopping;

        // Only the claim that had started before the stop.
        Assert.Single(world.Peer.Messages);
        Assert.Equal("accepted:1 pending:0 pending:0", await UnitsAsync(world));
    }

    [Fact]
    public async Task A_host_for_relays_delivers_them_and_leaves_direct_mail_queued()
    {
        await using var world = await WorldAsync();
        await world.Lab.EnqueueAsync("direct", "first@example.org");
        await world.Lab.SaveTenantRelayAsync(world.Peer.Port);
        await world.Lab.EnqueueAsync("relay", "second@example.org");
        await using var host = world.Host(kinds: "tenant_relay");
        using var client = host.CreateClient();

        await UntilAsync(async () => (await UnitsAsync(world)) == "accepted:1 pending:0");

        Assert.Single(world.Peer.Messages);
        Assert.Contains(world.Peer.Commands, x => x.StartsWith("AUTH", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task An_automatic_pause_is_told_once_in_the_log_without_addresses_and_counted()
    {
        await using var world = await WorldAsync();
        var lines = new System.Collections.Concurrent.ConcurrentQueue<(LogLevel Level, string Text)>();
        var counted = new System.Collections.Concurrent.ConcurrentQueue<long>();
        using var listener = new System.Diagnostics.Metrics.MeterListener
        {
            InstrumentPublished = (instrument, meters) =>
            {
                if (instrument.Name == "rystem.sending.automatic_pauses") meters.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => counted.Enqueue(value));
        listener.Start();
        // Older than the few minutes left to the dispatcher of the API, which exports the counter.
        await world.Lab.ExecuteAsync($"""
            UPDATE email_sending_controls SET paused_at=clock_timestamp()-interval '10 minutes', pause_automatic=true,
                pause_sample=200, pause_hard=40, announced=false WHERE tenant_id='{world.Lab.TenantId}'
            """);
        await using var host = world.Host().WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(new Lines(lines))));
        using var client = host.CreateClient();

        await UntilAsync(() => world.Lab.ScalarAsync<bool>($"""
            SELECT announced FROM email_sending_controls WHERE tenant_id='{world.Lab.TenantId}'
            """));
        await UntilAsync(() => Task.FromResult(lines.Any(x => x.Text.Contains(world.Lab.TenantId.ToString(), StringComparison.Ordinal))));
        await Task.Delay(TimeSpan.FromSeconds(2));

        var line = Assert.Single(lines, x => x.Text.Contains(world.Lab.TenantId.ToString(), StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Contains("200", line.Text, StringComparison.Ordinal);
        Assert.Contains("40", line.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("@", line.Text, StringComparison.Ordinal);
        Assert.NotEmpty(counted);
    }

    [Fact]
    public async Task A_fresh_pause_is_left_for_the_dispatcher_which_exports_the_counter()
    {
        await using var world = await WorldAsync();
        var older = Guid.NewGuid();
        await world.Lab.ExecuteAsync($"""
            INSERT INTO tenants(id,name) VALUES ('{older}','Older');
            UPDATE email_sending_controls SET paused_at=clock_timestamp()-CASE tenant_id WHEN '{older}'
                    THEN interval '10 minutes' ELSE interval '0' END,
                pause_automatic=true, pause_sample=200, pause_hard=40, announced=false
                WHERE tenant_id IN ('{older}','{world.Lab.TenantId}')
            """);
        await using var host = world.Host();
        using var client = host.CreateClient();

        // One statement takes every pause that is this host's to tell.
        await UntilAsync(() => world.Lab.ScalarAsync<bool>(
            $"SELECT announced FROM email_sending_controls WHERE tenant_id='{older}'"));

        Assert.False(await world.Lab.ScalarAsync<bool>(
            $"SELECT announced FROM email_sending_controls WHERE tenant_id='{world.Lab.TenantId}'"));
    }

    private sealed class Lines(System.Collections.Concurrent.ConcurrentQueue<(LogLevel, string)> lines) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => lines.Enqueue((logLevel, formatter(state, exception)));
        public void Dispose() { }
    }

    [Fact]
    public async Task A_disabled_host_touches_nothing()
    {
        await using var world = await WorldAsync();
        await world.Lab.EnqueueAsync("off", "first@example.org");
        await using var host = world.Host(enabled: false);
        using var client = host.CreateClient();

        await Task.Delay(TimeSpan.FromSeconds(2));

        Assert.Equal("pending:0", await UnitsAsync(world));
        Assert.Equal(0L, await world.Lab.ScalarAsync<long>("SELECT count(*) FROM email_delivery_nodes"));
        Assert.Equal(0, world.Peer.Connections);
    }

    [Fact]
    public void How_long_attempts_in_flight_may_take_to_finish_is_a_setting()
    {
        var egress = ("EmailDelivery:EgressCheckUrl", (string?)"https://echo.example/ip");
        Assert.Equal(TimeSpan.FromSeconds(120), Read("Production", Direct(egress)).Drain);
        Assert.Equal(TimeSpan.FromSeconds(45), Read("Production", Direct(egress, ("EmailDelivery:DrainSeconds", "45"))).Drain);
        foreach (var wrong in new[] { "0", "601", "soon" })
            Assert.Throws<InvalidOperationException>(() =>
                Read("Production", Direct(egress, ("EmailDelivery:DrainSeconds", wrong))));
    }

    [Fact]
    public void Behind_a_translating_gateway_the_host_names_no_local_address()
    {
        var options = Read("Production", ("MailHost:Role", "delivery"), ("EmailDelivery:Enabled", "true"),
            ("EmailDelivery:TranslatedEgress", "true"), ("EmailDelivery:EgressCheckUrl", "https://echo.example/ip"));

        Assert.Equal([IPAddress.Any], options.LocalAddresses);
    }

    [Theory]
    // Named addresses and translation contradict each other.
    [InlineData("EmailDelivery:LocalAddresses", "203.0.113.5")]
    // Without the echo service nothing confirms which public address mail leaves from.
    [InlineData("EmailDelivery:EgressCheckUrl", null)]
    public void Translated_egress_that_cannot_be_checked_stops_the_host(string key, string? value)
    {
        (string, string?)[] values =
        [
            ("MailHost:Role", "delivery"), ("EmailDelivery:Enabled", "true"), ("EmailDelivery:TranslatedEgress", "true"),
            ("EmailDelivery:EgressCheckUrl", "https://echo.example/ip")
        ];
        Assert.Throws<InvalidOperationException>(() =>
            Read("Production", values.Where(x => x.Item1 != key).Append((key, value)).ToArray()));
    }

    [Fact]
    public async Task A_replica_behind_a_translating_gateway_checks_its_egress_and_delivers()
    {
        await using var world = await WorldAsync();
        await world.Lab.ExecuteAsync("UPDATE email_direct_addresses SET local_address='0.0.0.0', checks_revision=checks_revision+1");
        await world.Lab.EnqueueAsync("translated", "first@example.org");
        await using var host = world.Host(changes:
            [("EmailDelivery:LocalAddresses", null), ("EmailDelivery:TranslatedEgress", "true")]);
        using var client = host.CreateClient();

        await UntilAsync(async () => (await UnitsAsync(world)) == "accepted:1");

        Assert.Single(world.Peer.Messages);
    }

    [Fact]
    public async Task A_replica_whose_address_checks_fail_leaves_the_mail_to_the_others()
    {
        await using var world = await WorldAsync();
        await using (var good = world.Host())
        using (good.CreateClient())
            await UntilAsync(() => PassedAsync(world));
        await world.Lab.EnqueueAsync("shared", "first@example.org");
        // Its way out is another public address: the checks of this replica fail.
        await using var broken = world.Host(changes:
            [("EmailDelivery:NodeName", "node-2"), ("EmailDelivery:EgressCheckUrl", world.OtherEgressUrl)]);
        using var brokenClient = broken.CreateClient();
        await UntilAsync(() => world.Lab.ScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM email_delivery_preflights WHERE node='node-2' AND checked_at IS NOT NULL AND NOT passed)"));

        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.Equal("pending:0", await UnitsAsync(world));

        await using var again = world.Host();
        using var againClient = again.CreateClient();
        await UntilAsync(async () => (await UnitsAsync(world)) == "accepted:1");
        Assert.Single(world.Peer.Messages);
    }

    [Fact]
    public async Task The_delivery_role_has_probes_and_is_alive_but_not_ready_while_it_drains()
    {
        await using var world = await WorldAsync();
        await world.Lab.EnqueueAsync("probe", "first@example.org");
        world.Peer.FinalReplyDelay = TimeSpan.FromSeconds(8);
        await using var host = world.Host();
        host.UseKestrel(x => x.Listen(IPAddress.Loopback, 0));
        using var client = host.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        await UntilAsync(() => Task.FromResult(world.Peer.Messages.Count == 1));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);

        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        // Time for a server that stopped listening first to have done so, well inside the eight seconds of the attempt.
        await Task.Delay(TimeSpan.FromSeconds(1));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health/ready")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Equal("handing_off:1", await UnitsAsync(world));
        await UntilAsync(async () => (await UnitsAsync(world)) == "accepted:1");
    }

    [Fact]
    public async Task The_delivery_role_tells_the_autoscaler_how_much_mail_is_due()
    {
        await using var world = await WorldAsync();
        await world.Lab.EnqueueAsync("one", "first@example.org");
        await world.Lab.EnqueueAsync("two", "second@example.org");
        await using var holding = new NpgsqlConnection(Scoped);
        await holding.OpenAsync();
        await using var transaction = await holding.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand("SELECT 1 FROM email_outbox_deliveries FOR UPDATE", holding, transaction))
            await hold.ExecuteNonQueryAsync();
        await using var host = world.Host(changes: [("Scaling:MetricsEnabled", "true")]);
        using var client = host.CreateClient();

        var response = await client.GetAsync("/metrics/scaling");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\nrystem_delivery_backlog 2\n", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stopping_lets_the_attempt_in_flight_finish()
    {
        await using var world = await WorldAsync();
        await world.Lab.EnqueueAsync("drain", "first@example.org");
        world.Peer.FinalReplyDelay = TimeSpan.FromSeconds(3);
        var host = world.Host();
        using (host.CreateClient())
        {
            await UntilAsync(() => Task.FromResult(world.Peer.Messages.Count == 1));
            await host.DisposeAsync();
        }

        Assert.Equal("accepted:1", await UnitsAsync(world));
        Assert.Single(world.Peer.Messages);
    }
}
