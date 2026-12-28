using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Rystem.CommunicationServices.Applications.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>From the mail event to a signed request at a receiver on loopback, over the real functions, client and
/// dispatcher (003-AC-04 to AC-07).</summary>
[Collection("DKIM signing")]
public sealed class WebhookDispatchTests : PostgresHostFixture
{
    private const string First = "first@example.org", Second = "second@example.net";
    private static CancellationToken Ct => CancellationToken.None;

    private sealed class Run(WebhookLab hooks, WebhookTestReceiver receiver) : IAsyncDisposable
    {
        public WebhookLab Hooks => hooks;
        public WebhookTestReceiver Receiver => receiver;
        public SafeWebhookClient Client { get; } = new(hooks.Resolver,
            new WebhookDestinationOptions(AllowPrivate: true, AllowAnyPort: true) { TrustPolicy = receiver.Trust });
        public string Url => receiver.Url();
        public Task<IReadOnlyList<WebhookAttemptResult>> DeliverAsync() => hooks.RunAsync(hooks.Dispatcher(Client));
        public Task DueAsync() => hooks.Lab.ExecuteAsync(
            "UPDATE email_webhook_deliveries SET next_attempt_at=clock_timestamp() WHERE state='pending'");

        public async ValueTask DisposeAsync()
        {
            await receiver.DisposeAsync();
            await hooks.DisposeAsync();
        }
    }

    private async Task<Run> StartAsync() =>
        new(await WebhookLab.CreateAsync(ScopedConnection, schema), await WebhookTestReceiver.StartAsync("receiver.test"));

    private sealed class Testing : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "Rystem";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static void Verified(ReceivedWebhook received, params string[] secrets)
    {
        var signatures = received.Headers["webhook-signature"].Split(' ');
        Assert.Equal(secrets.Length, signatures.Length);
        foreach (var secret in secrets)
            Assert.True(WebhookSignature.Verify(WebhookSignature.ParseSecret(secret)!, received.Headers["webhook-id"],
                received.Headers["webhook-timestamp"], received.Headers["webhook-signature"], received.Body, DateTimeOffset.UtcNow));
        using var body = JsonDocument.Parse(received.Body);
        Assert.Equal(received.Headers["webhook-id"], body.RootElement.GetProperty("id").GetString());
    }

    private static JsonElement Body(ReceivedWebhook received) => JsonDocument.Parse(received.Body).RootElement.Clone();

    [Fact]
    public async Task A_test_activates_and_the_events_that_follow_arrive_signed_without_addresses()
    {
        await using var run = await StartAsync();
        var hooks = run.Hooks;
        var (id, secret) = await hooks.EndpointAsync(run.Url, activate: false);
        Assert.Equal(WebhookOutcome.Done, await hooks.Service.TestAsync(hooks.Actor, id, Ct));

        Assert.Equal([WebhookAttemptResult.Succeeded], await run.DeliverAsync());
        var test = Assert.Single(run.Receiver.Requests);
        Verified(test, secret);
        Assert.Equal("webhook.test", Body(test).GetProperty("type").GetString());
        Assert.Equal("{}", Body(test).GetProperty("data").GetRawText());
        Assert.Equal("active", (await hooks.ReadAsync(id)).State);

        var message = await hooks.Lab.EnqueueAsync("signed", First, Second);
        await hooks.Lab.ExecuteAsync($"UPDATE email_outbox_recipients SET state='accepted', reply_code=250 WHERE message_id='{message}'");
        Assert.Equal(3, (await run.DeliverAsync()).Count(x => x == WebhookAttemptResult.Succeeded));

        var events = run.Receiver.Requests.Skip(1).ToArray();
        Assert.All(events, x => Verified(x, secret));
        Assert.Equal(["email.accepted", "email.relayed", "email.relayed"],
            events.Select(x => Body(x).GetProperty("type").GetString()!).Order());
        Assert.All(events, x =>
        {
            var text = Encoding.UTF8.GetString(x.Body);
            Assert.DoesNotContain("example", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Subject", text, StringComparison.Ordinal);
        });
        Assert.Equal(await hooks.Lab.ScalarAsync<string>("SELECT string_agg('evt_' || replace(id::text,'-',''), ',' ORDER BY id) FROM email_events"),
            string.Join(',', events.Select(x => x.Headers["webhook-id"]).Order()));
    }

    [Fact]
    public async Task A_refused_delivery_is_sent_again_with_the_same_id_and_bytes()
    {
        await using var run = await StartAsync();
        var (_, secret) = await run.Hooks.EndpointAsync(run.Url);
        var status = StatusCodes.Status500InternalServerError;
        run.Receiver.Respond = context =>
        {
            context.Response.StatusCode = status;
            return Task.CompletedTask;
        };
        await run.Hooks.EventAsync("email.bounced");

        Assert.Equal([WebhookAttemptResult.Retrying], await run.DeliverAsync());
        Assert.Empty(await run.DeliverAsync());
        var wait = await run.Hooks.Lab.ScalarAsync<double>(
            "SELECT extract(epoch FROM next_attempt_at - clock_timestamp())::double precision FROM email_webhook_deliveries");
        Assert.InRange(wait, 1, 5);
        status = StatusCodes.Status200OK;
        await Task.Delay(TimeSpan.FromSeconds(1.1));
        await run.DueAsync();
        Assert.Equal([WebhookAttemptResult.Succeeded], await run.DeliverAsync());

        var (first, second) = (run.Receiver.Requests[0], run.Receiver.Requests[1]);
        Assert.Equal(first.Headers["webhook-id"], second.Headers["webhook-id"]);
        Assert.Equal(first.Body, second.Body);
        Assert.NotEqual(first.Headers["webhook-timestamp"], second.Headers["webhook-timestamp"]);
        Assert.NotEqual(first.Headers["webhook-signature"], second.Headers["webhook-signature"]);
        Verified(first, secret);
        Verified(second, secret);
    }

    [Fact]
    public async Task An_answer_with_a_status_below_100_is_recorded_like_any_failure()
    {
        await using var run = await StartAsync();
        var (id, _) = await run.Hooks.EndpointAsync(run.Url);
        run.Receiver.RawAnswer = "HTTP/1.1 099 Odd\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
        await run.Hooks.EventAsync();

        Assert.Equal([WebhookAttemptResult.Retrying], await run.DeliverAsync());

        var listed = Assert.Single(await run.Hooks.Endpoints.DeliveriesAsync(run.Hooks.Actor, id, null, null, 10, Ct));
        var attempt = Assert.Single(listed.History);
        Assert.Equal((null, "response"), (attempt.StatusCode, attempt.Failure));
    }

    [Fact]
    public async Task The_address_is_sent_only_where_asked_and_only_while_the_message_has_it()
    {
        await using var run = await StartAsync();
        var hooks = run.Hooks;
        var (asked, _) = await hooks.EndpointAsync(run.Receiver.Url(path: "/asked"), ["email.relayed"], includeRecipient: true);
        await hooks.EndpointAsync(run.Receiver.Url(path: "/plain"), ["email.relayed"]);
        async Task<Dictionary<string, string?>> RelayedAsync(string idempotency, Func<Guid, Task>? before = null)
        {
            var message = await hooks.Lab.EnqueueAsync(idempotency, First, Second);
            await hooks.Lab.ExecuteAsync($"UPDATE email_outbox_recipients SET state='accepted' WHERE message_id='{message}' AND ordinal=2");
            if (before is not null) await before(message);
            var seen = run.Receiver.Requests.Count;
            await run.DeliverAsync();
            return run.Receiver.Requests.Skip(seen).ToDictionary(x => x.Path, x =>
                Body(x).GetProperty("data").TryGetProperty("recipient", out var address) ? address.GetString() : null);
        }

        var first = await RelayedAsync("opt-in");
        Assert.Equal(Second, first["/asked"]);
        Assert.Null(first["/plain"]);

        var purged = await RelayedAsync("purged", message => hooks.Lab.ExecuteAsync(
            "UPDATE email_outbox SET state='sent', completed_at=clock_timestamp(), recipients=NULL, reply_to=NULL, subject=NULL, "
            + $"text_body=NULL, html_body=NULL, from_display_name=NULL, payload_purged_at=clock_timestamp() WHERE id='{message}'"));
        Assert.Null(purged["/asked"]);

        var withdrawn = await RelayedAsync("withdrawn", _ => hooks.Service.UpdateAsync(hooks.Actor, asked,
            new(run.Receiver.Url(path: "/asked"), ["email.relayed"], false), 1, Ct));
        Assert.Null(withdrawn["/asked"]);
    }

    [Fact]
    public async Task During_a_rotation_every_request_verifies_with_both_secrets()
    {
        await using var run = await StartAsync();
        var (id, first) = await run.Hooks.EndpointAsync(run.Url);
        var second = (await run.Hooks.Service.RotateAsync(run.Hooks.Actor, id, 24, 1, Ct)).Secret!;
        await run.Hooks.EventAsync();

        await run.DeliverAsync();

        Verified(Assert.Single(run.Receiver.Requests), second, first);
    }

    [Fact]
    public async Task A_name_that_has_come_to_lead_inside_receives_nothing()
    {
        await using var run = await StartAsync();
        var hooks = run.Hooks;
        var (id, _) = await hooks.EndpointAsync(run.Url);
        await hooks.EventAsync();
        var strict = new SafeWebhookClient(hooks.Resolver,
            new WebhookDestinationOptions(AllowAnyPort: true) { TrustPolicy = run.Receiver.Trust });

        Assert.Equal([WebhookAttemptResult.Retrying], await hooks.RunAsync(hooks.Dispatcher(strict)));

        Assert.Equal(0, run.Receiver.Connections);
        var attempt = Assert.Single(Assert.Single(await hooks.Endpoints.DeliveriesAsync(hooks.Actor, id, null, null, 10, Ct)).History);
        Assert.Equal((null, "address"), (attempt.StatusCode, attempt.Failure));
    }

    [Fact]
    public async Task A_secret_that_cannot_be_read_sends_nothing_and_uses_no_attempt()
    {
        await using var run = await StartAsync();
        var hooks = run.Hooks;
        var (id, _) = await hooks.EndpointAsync(run.Url);
        await hooks.EventAsync();
        using var other = new WebhookSecretProtector("another", Enumerable.Range(1, 32).Select(x => (byte)x).ToArray());

        Assert.Equal([WebhookAttemptResult.Postponed], await hooks.RunAsync(hooks.Dispatcher(run.Client, other)));

        Assert.Equal(0, run.Receiver.Connections);
        var delivery = Assert.Single(await hooks.Endpoints.DeliveriesAsync(hooks.Actor, id, null, null, 10, Ct));
        Assert.Equal(("pending", 0, 0), (delivery.State, delivery.Attempts, delivery.History.Count));
        Assert.Null((await hooks.ReadAsync(id)).FailingSince);
        Assert.InRange(delivery.NextAttemptAt!.Value - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(6));
    }

    [Fact]
    public async Task The_worker_logs_and_counts_nothing_of_the_destination_the_secret_or_the_message()
    {
        await using var run = await StartAsync();
        var hooks = run.Hooks;
        const string token = "path-token-5f1d2c";
        var (id, secret) = await hooks.EndpointAsync(run.Receiver.Url(path: "/hook/" + token), includeRecipient: true);
        var answered = 0;
        run.Receiver.Respond = context =>
        {
            context.Response.StatusCode = Interlocked.Increment(ref answered) == 1 ? 500 : 410;
            return Task.CompletedTask;
        };
        var message = await hooks.Lab.EnqueueAsync("private", First, Second);
        await hooks.Lab.ExecuteAsync($"UPDATE email_outbox_recipients SET state='accepted' WHERE message_id='{message}'");

        var logs = new CapturedLogs();
        var counted = new List<string>();
        using var meter = new Meter(WorkerTelemetry.MeterName);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (ReferenceEquals(instrument.Meter, meter)) owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            lock (counted)
                counted.Add(instrument.Name + " " + string.Join(",", tags.ToArray().Select(x => $"{x.Key}={x.Value}")));
        });
        listener.Start();
        using var telemetry = new WorkerTelemetry(meter);
        await using var services = new ServiceCollection()
            .AddLogging(x => x.AddProvider(logs).SetMinimumLevel(LogLevel.Trace))
            .AddSingleton(hooks.Dispatcher(run.Client)).AddSingleton(telemetry).BuildServiceProvider();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MailEvents:WebhookDispatchEnabled"] = "true",
            ["ConnectionStrings:PostgresWebhookDispatch"] = hooks.DispatchConnection
        }).Build();
        using var worker = new WebhookDispatchHostedService(configuration, services, new Testing(),
            services.GetRequiredService<ILogger<WebhookDispatchHostedService>>());

        await worker.StartAsync(Ct);
        for (var i = 0; i < 200 && (await hooks.ReadAsync(id)).State != "disabled"; i++) await Task.Delay(100);
        await worker.StopAsync(Ct);

        Assert.Equal("disabled", (await hooks.ReadAsync(id)).State);
        Assert.Contains("disabled automatically", logs.Text, StringComparison.Ordinal);
        Assert.Contains("rystem.webhooks.attempts outcome=disabled", counted);
        var seen = logs.Text + "\n" + string.Join('\n', counted);
        foreach (var kept in new[] { token, "receiver.test", secret, secret["whsec_".Length..], First, Second })
            Assert.DoesNotContain(kept, seen, StringComparison.OrdinalIgnoreCase);
        Assert.NotEmpty(run.Receiver.Requests);
        Assert.All(run.Receiver.Requests, x => Assert.DoesNotContain(Encoding.UTF8.GetString(x.Body), seen));
        Assert.Contains(run.Receiver.Requests, x => Encoding.UTF8.GetString(x.Body).Contains("example", StringComparison.Ordinal));
    }
}
