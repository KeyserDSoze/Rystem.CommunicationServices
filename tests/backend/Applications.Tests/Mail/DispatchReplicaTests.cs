using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>The web application's dispatcher with several copies and while one of them is removed.</summary>
[Collection("DKIM signing")]
public sealed class DispatchReplicaTests : PostgresHostFixture
{
    private static CancellationToken Ct => CancellationToken.None;

    private async Task<(DeliveryLab Lab, Dictionary<string, string?> Settings)> LabAsync(FakeSmtpPeer peer)
    {
        var lab = await DeliveryLab.CreateAsync(ScopedConnection, schema, null);
        await lab.SelectAsync(Domains.Mail.TransportKind.PlatformRelay);
        return (lab, new()
        {
            ["EmailOutbox:DispatchEnabled"] = "true",
            ["EmailDkim:Enabled"] = "true",
            ["EmailDkim:WrappingKeyId"] = "synthetic",
            ["EmailDkim:WrappingKeyBase64"] = Convert.ToBase64String(lab.WrappingKey),
            ["EmailSmtp:Host"] = "localhost",
            ["EmailSmtp:Port"] = peer.Port.ToString(),
            ["EmailSmtp:Tls"] = "StartTls",
            ["ConnectionStrings:PostgresOutboxWorker"] = lab.WorkerConnection,
            ["ConnectionStrings:PostgresDkimSigning"] = lab.SigningConnection
        });
    }

    private WebApplicationFactory<Program> Dispatcher(Dictionary<string, string?> settings, FakeSmtpPeer peer) =>
        MakeFactory(Initial).WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            builder.ConfigureTestServices(services => services.AddSingleton(peer.Trust));
        });

    private static async Task UntilAsync(Func<Task<bool>> done)
    {
        var watch = Stopwatch.StartNew();
        while (!await done())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(40), "The expected state was not reached in time.");
            await Task.Delay(100);
        }
    }

    private static Task<string> StatesAsync(DeliveryLab lab) => lab.ScalarAsync<string>(
        "SELECT string_agg(state || ':' || attempts, ' ' ORDER BY state) FROM email_outbox_deliveries");

    [Fact]
    public async Task Stopping_a_dispatcher_lets_the_message_in_flight_finish()
    {
        await using var peer = new FakeSmtpPeer { FinalReplyDelay = TimeSpan.FromSeconds(3) };
        var (lab, settings) = await LabAsync(peer);
        await using var _ = lab;
        await lab.EnqueueAsync("drain", "first@example.org");
        var host = Dispatcher(settings, peer);
        using (host.CreateClient())
        {
            await UntilAsync(() => Task.FromResult(peer.Messages.Count == 1));
            await host.DisposeAsync();
        }

        Assert.Equal("accepted:1", await StatesAsync(lab));
    }

    [Fact]
    public async Task How_long_a_stopping_dispatcher_waits_is_a_setting()
    {
        await using var peer = new FakeSmtpPeer();
        var (lab, settings) = await LabAsync(peer);
        await using var _ = lab;
        settings["EmailOutbox:DrainSeconds"] = "45";
        await using (var host = Dispatcher(settings, peer))
        using (host.CreateClient())
            Assert.Equal(TimeSpan.FromSeconds(75),
                host.Services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout);

        settings["EmailOutbox:DrainSeconds"] = "0";
        await using var wrong = Dispatcher(settings, peer);
        Assert.ThrowsAny<Exception>(() => wrong.CreateClient());
    }

    [Fact]
    public async Task A_slow_relay_of_one_organization_does_not_keep_the_others_waiting()
    {
        // Takes the message and never answers.
        await using var slow = new FakeSmtpPeer { Stall = PeerDrop.FinalReply };
        await using var platform = new FakeSmtpPeer();
        var (lab, settings) = await LabAsync(platform);
        await using var _ = lab;
        await lab.SaveTenantRelayAsync(slow.Port);
        var other = await lab.AddOrganizationAsync("other.test");
        settings["EmailDelivery:CredentialKeyId"] = "relay-test-v1";
        settings["EmailDelivery:CredentialKey"] = Convert.ToBase64String(Enumerable.Range(64, 32).Select(x => (byte)x).ToArray());
        settings["EmailDelivery:LabAllowPrivateDestinations"] = "true";
        settings["EmailOutbox:DrainSeconds"] = "1";
        for (var i = 0; i < 5; i++) await lab.EnqueueAsync("slow-" + i, $"person{i}@example.org");
        await using var host = Dispatcher(settings, platform);
        using var client = host.CreateClient();
        await UntilAsync(() => Task.FromResult(slow.Messages.Count >= 1));

        await other.EnqueueAsync("quick", "someone@example.org");
        var waited = Stopwatch.StartNew();
        await UntilAsync(() => Task.FromResult(platform.Messages.Count == 1));

        Assert.InRange(waited.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(20));
        // The slow organization has its two attempts and no more, however much it has queued.
        await Task.Delay(TimeSpan.FromSeconds(8));
        Assert.Equal(2, slow.Messages.Count);
    }

    [Theory]
    [InlineData("EmailOutbox:DispatchConcurrency", "0")]
    [InlineData("EmailOutbox:DispatchConcurrency", "33")]
    [InlineData("EmailOutbox:DispatchPerOrganization", "0")]
    [InlineData("EmailOutbox:DispatchPerOrganization", "9")]
    public async Task A_wrong_concurrency_stops_the_dispatcher(string key, string value)
    {
        await using var peer = new FakeSmtpPeer();
        var (lab, settings) = await LabAsync(peer);
        await using var _ = lab;
        settings[key] = value;
        await using var host = Dispatcher(settings, peer);
        Assert.ThrowsAny<Exception>(() => host.CreateClient());
    }

    [Fact]
    public async Task Two_dispatching_replicas_send_every_message_once()
    {
        await using var peer = new FakeSmtpPeer();
        var (lab, settings) = await LabAsync(peer);
        await using var _ = lab;
        for (var i = 0; i < 4; i++) await lab.EnqueueAsync("both-" + i, $"person{i}@example.org");
        await using var first = Dispatcher(settings, peer);
        await using var second = Dispatcher(settings, peer);
        using var one = first.CreateClient();
        using var two = second.CreateClient();

        // Two replicas are two processes; here they share the one signing slot of this process (ADR 0027), so a
        // message can be put off before anything is sent. It is made due again instead of waiting for its backoff.
        await UntilAsync(async () =>
        {
            await lab.ExecuteAsync("""
                UPDATE email_outbox_deliveries SET next_attempt_at=clock_timestamp()
                WHERE state='pending' AND reason='signing_unavailable'
                """);
            return await lab.ScalarAsync<long>(
                "SELECT count(*) FROM email_outbox_deliveries WHERE state='accepted'") == 4;
        });

        Assert.Equal(4, peer.Messages.Count);
    }

    [Fact]
    public async Task The_dispatcher_tells_the_autoscaler_how_much_mail_is_due()
    {
        await using var peer = new FakeSmtpPeer();
        var (lab, settings) = await LabAsync(peer);
        await using var _ = lab;
        for (var i = 0; i < 4; i++) await lab.EnqueueAsync("queued-" + i, $"person{i}@example.org");
        await lab.ExecuteAsync("""
            UPDATE email_outbox_deliveries SET next_attempt_at=clock_timestamp()+interval '1 hour'
            WHERE message_id IN (SELECT id FROM email_outbox WHERE idempotency_key='queued-3')
            """);
        // Held rows are counted and cannot be claimed, so the figure does not move while it is read.
        await using var holding = new NpgsqlConnection(ScopedConnection);
        await holding.OpenAsync();
        await using var transaction = await holding.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand("SELECT 1 FROM email_outbox_deliveries FOR UPDATE", holding, transaction))
            await hold.ExecuteNonQueryAsync();
        settings["Scaling:MetricsEnabled"] = "true";
        await using var host = Dispatcher(settings, peer);
        using var client = host.CreateClient();

        var response = await client.GetAsync("/metrics/scaling");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains("# TYPE rystem_delivery_backlog gauge\n", text, StringComparison.Ordinal);
        Assert.Contains("\nrystem_delivery_backlog 3\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("example", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_dispatcher_tells_an_automatic_pause_once_in_the_log()
    {
        await using var peer = new FakeSmtpPeer();
        var (lab, settings) = await LabAsync(peer);
        await using var _ = lab;
        var lines = new System.Collections.Concurrent.ConcurrentQueue<(LogLevel Level, string Text)>();
        await lab.ExecuteAsync($"""
            UPDATE email_sending_controls SET paused_at=clock_timestamp(), pause_automatic=true, pause_sample=200,
                pause_hard=40, announced=false WHERE tenant_id='{lab.TenantId}'
            """);
        await using var host = Dispatcher(settings, peer).WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(new Lines(lines))));
        using var client = host.CreateClient();

        await UntilAsync(() => Task.FromResult(lines.Any(x => x.Text.Contains(lab.TenantId.ToString(), StringComparison.Ordinal))));
        await Task.Delay(TimeSpan.FromSeconds(2));

        var line = Assert.Single(lines, x => x.Text.Contains(lab.TenantId.ToString(), StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.DoesNotContain("@", line.Text, StringComparison.Ordinal);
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
    public async Task Scaling_figures_are_off_unless_asked_for()
    {
        await using var peer = new FakeSmtpPeer();
        var (lab, settings) = await LabAsync(peer);
        await using var _ = lab;
        await using var host = Dispatcher(settings, peer);
        using var client = host.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/metrics/scaling")).StatusCode);
    }
}
