using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Rystem.CommunicationServices.MailHost.Hosting;
using Rystem.CommunicationServices.MailHost.Submission;
using Rystem.CommunicationServices.MailHost.Tests.Smtp;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;
using static Rystem.CommunicationServices.MailHost.Tests.Submission.SubmissionWorld;

namespace Rystem.CommunicationServices.MailHost.Tests.Submission;

/// <summary>The submission role as a process: its settings, database roles, certificate and health, and what it
/// leaves in logs and metrics.</summary>
[Collection("DKIM signing")]
public sealed class SubmissionHostTests : SubmissionHostFixture
{
    private sealed class Environment_(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "MailHost";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private static SubmissionOptions Read(params (string, string?)[] values) =>
        SubmissionOptions.Read(new ConfigurationBuilder().AddInMemoryCollection(
            values.Select(x => KeyValuePair.Create(x.Item1, x.Item2))).Build(), new Environment_("Production"));

    [Fact]
    public void Submission_is_off_until_enabled_and_listens_on_the_submission_ports()
    {
        var off = Read(("MailHost:Role", "submission"));
        Assert.Equal((false, 8081), (off.Enabled, off.HealthPort));

        var on = Read(("MailHost:Role", "submission"), ("Submission:Enabled", "true"),
            ("MailPlatform:SubmissionHostName", "SMTP.platform.test"));
        Assert.Equal((true, "smtp.platform.test", 5870, 4650), (on.Enabled, on.HostName, on.Port, on.ImplicitTlsPort));
        Assert.Equal((50, 30, true), (on.Limits.PerSource, on.MaximumConnectionsPerPrincipal, on.RequireCertificate));
        Assert.Equal(TimeSpan.FromSeconds(30), on.Revalidate);
    }

    [Theory]
    [InlineData("MailPlatform:SubmissionHostName", null)]
    [InlineData("Submission:Port", "0")]
    [InlineData("Submission:ImplicitTlsPort", "70000")]
    [InlineData("Submission:MaximumConnectionsPerPrincipal", "0")]
    [InlineData("Submission:AuthenticationFailureDelayMilliseconds", "0")]
    [InlineData("Submission:RevalidateSeconds", "0")]
    // A revoked session ends within a minute (009-AC-04).
    [InlineData("Submission:RevalidateSeconds", "31")]
    public void A_wrong_setting_stops_the_host(string key, string? value)
    {
        var values = new (string, string?)[]
        {
            ("MailHost:Role", "submission"), ("Submission:Enabled", "true"), ("MailPlatform:SubmissionHostName", "smtp.platform.test")
        };
        Assert.Throws<InvalidOperationException>(() => Read(values.Where(x => x.Item1 != key).Append((key, value)).ToArray()));
    }

    [Fact]
    public async Task A_running_host_is_alive_and_ready_and_the_probe_asks_its_health_port()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        using var client = host.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
        Assert.Equal(9100, HealthProbe.Port(name => name switch
        {
            "MailHost__Role" => "submission", "Submission__HealthPort" => "9100", _ => null
        }));
    }

    [Fact]
    public async Task A_disabled_host_opens_no_listener_and_is_not_ready()
    {
        await using var host = MxHostFixture.Host(new() { ["MailHost:Role"] = "submission", ["Submission:HealthPort"] = "0" });
        using var client = host.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health/ready")).StatusCode);
        Assert.Null(host.Services.GetService(typeof(SubmissionListeners)));
    }

    [Theory]
    [InlineData("ConnectionStrings:PostgresMailAuth")]
    [InlineData("ConnectionStrings:PostgresMailSubmit")]
    [InlineData("ContentStorage:Mode")]
    [InlineData("swapped-role")]
    [InlineData("owner-role")]
    [InlineData("no-certificate")]
    public async Task A_host_that_cannot_work_safely_does_not_start(string problem)
    {
        await using var world = await WorldAsync();
        var settings = world.Settings();
        var environment = "Testing";
        switch (problem)
        {
            case "swapped-role":
                settings["ConnectionStrings:PostgresMailSubmit"] = world.AuthRole;
                break;
            case "owner-role":
                settings["ConnectionStrings:PostgresMailSubmit"] = world.Lab.Delivery.ScopedConnection;
                break;
            case "no-certificate":
                environment = "Production";
                settings["Certificates:Enabled"] = "false";
                settings["ContentStorage:Local:AllowInProduction"] = "true";
                settings["Submission:Port"] = "15870";
                settings["Submission:ImplicitTlsPort"] = "14650";
                settings["Submission:HealthPort"] = "18089";
                settings["Submission:AuthenticationFailureDelayMilliseconds"] = "100";
                break;
            default:
                settings[problem] = "";
                break;
        }
        await using var host = MxHostFixture.Host(settings, environment);

        Assert.ThrowsAny<InvalidOperationException>(() => host.CreateClient());
    }

    [Fact]
    public async Task A_refusal_for_a_limit_or_a_pause_is_counted_by_reason_only()
    {
        var tags = new ConcurrentQueue<string>();
        using var meter = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Name == "rystem.smtp.sending_refusals") listener.EnableMeasurementEvents(instrument);
            }
        };
        meter.SetMeasurementEventCallback<long>((_, _, values, _) =>
            tags.Enqueue(string.Join(',', values.ToArray().Select(x => $"{x.Key}={x.Value}"))));
        meter.Start();
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await world.Lab.Delivery.ExecuteAsync("UPDATE email_sending_settings SET per_message=1");

        await using (var wire = await world.SecuredAsync(host))
        {
            await wire.CommandAsync("AUTH PLAIN " + Plain(Address, world.Password));
            Assert.StartsWith("250 ", await wire.CommandAsync($"MAIL FROM:<{Address}>"));
            Assert.StartsWith("250 ", await wire.CommandAsync("RCPT TO:<a@example.org>"));
            Assert.StartsWith("452 4.5.3 ", await wire.CommandAsync("RCPT TO:<b@example.org>"));
            await wire.CommandAsync("RSET");
            await world.Lab.Delivery.ExecuteAsync($"""
                UPDATE email_sending_controls SET paused_at=clock_timestamp(), pause_automatic=false, pause_reason='Synthetic'
                WHERE tenant_id='{world.Lab.Delivery.TenantId}'
                """);
            Assert.StartsWith("451 4.7.1 ", await wire.CommandAsync($"MAIL FROM:<{Address}>"));
            await wire.CommandAsync("QUIT");
            await wire.ClosedAsync();
        }

        Assert.Equal(["reason=too_many_recipients", "reason=paused"], tags);
    }

    private sealed class Provider(CapturedLog log) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => log;
        public void Dispose() { }
    }

    [Fact]
    public async Task Sessions_leave_only_counters_and_random_ids()
    {
        var tags = new ConcurrentQueue<string>();
        using var meter = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Name.StartsWith("rystem.smtp.", StringComparison.Ordinal)) listener.EnableMeasurementEvents(instrument);
            }
        };
        meter.SetMeasurementEventCallback<long>((instrument, _, values, _) =>
        {
            foreach (var tag in values) tags.Enqueue($"{instrument.Name} {tag.Key}={tag.Value}");
        });
        meter.Start();
        var log = new CapturedLog();
        await using var world = await WorldAsync();
        await using var host = world.Start(new Provider(log));

        await using (var wire = await world.SecuredAsync(host))
        {
            await wire.CommandAsync("AUTH PLAIN " + Plain("secret-user@mail.test", "secret-password"));
            await wire.CommandAsync("AUTH PLAIN " + Plain(Address, world.Password));
            await wire.CommandAsync("XSECRET secret-argument");
            await wire.CommandAsync("MAIL FROM:<secret-other@mail.test>");
            Assert.StartsWith("250 ", await SubmissionWorld.SendAsync(wire,
                SubmissionLab.Message("X-Secret: secret-header\r\n", "secret-body\r\n"), Address, "secret-recipient@example.org"));
            await world.Lab.Mail.ExecuteAsync("ALTER TABLE email_send_tenant_budget RENAME TO unavailable_budget");
            Assert.StartsWith("451 ", await wire.CommandAsync($"MAIL FROM:<{Address}>"));
            await wire.CommandAsync("QUIT");
            await wire.ClosedAsync();
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!tags.Contains("rystem.smtp.sessions ended=quit")) await Task.Delay(50, deadline.Token);

        var everything = string.Join('\n', log.Lines.Concat(tags));
        foreach (var secret in new[] { "secret", "sender@", "@mail.test", "@example.org", world.Password, "Hello there",
            Base64("secret-password"), Plain(Address, world.Password), "rystem_test" })
            Assert.DoesNotContain(secret, everything, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("rystem.smtp.authentications result=success", tags);
        Assert.Contains("rystem.smtp.authentications result=failed", tags);
    }
}
