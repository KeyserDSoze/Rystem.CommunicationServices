using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Rystem.CommunicationServices.Applications.Email;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>What waiting costs an attempt: for the signer, for time inside the claim's lease, and for a turn to claim while
/// the process stops.</summary>
[Collection("DKIM signing")]
public sealed class DeliveryWaitTests : PostgresHostFixture
{
    private const string First = "first@example.org";
    private static CancellationToken Ct => CancellationToken.None;

    private Task<DeliveryLab> LabAsync() => DeliveryLab.CreateAsync(ScopedConnection, schema);

    [Theory]
    [InlineData(0)]
    [InlineData(52_428_800)]
    public async Task A_claim_is_held_at_least_as_long_as_the_service_counts_on(long bytes)
    {
        await using var lab = await LabAsync();
        await lab.EnqueueAsync("lease", First);
        if (bytes > 0) await lab.ExecuteAsync($"UPDATE email_outbox SET attachment_count=1, content_bytes={bytes}");

        await ((IDeliveryStore)lab.Store).ClaimAsync([Domains.Mail.TransportKind.PlatformRelay], Ct);

        var held = await lab.ScalarAsync<double>(
            "SELECT extract(epoch FROM lease_until - clock_timestamp())::float8 FROM email_outbox_deliveries");
        Assert.InRange(held - DeliveryService.ClaimLease(bytes).TotalSeconds, -10, 1);
    }

    [Fact]
    public async Task An_attempt_with_too_little_of_its_claim_left_goes_back_without_being_counted()
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("late", First);
        await using var peer = new FakeSmtpPeer();
        var clock = new Clock();
        var service = lab.Service(DeliveryLab.Transport(peer), new SlowSigner(lab.Signer, clock, 100), clock);

        Assert.Equal(DispatchCycleResult.NotStarted, await service.RunOnceAsync(Ct));

        Assert.Equal(0, peer.Connections);
        Assert.Equal(("pending", 0, null), await lab.UnitAsync(message));
    }

    [Fact]
    public async Task Nothing_leaves_once_the_time_left_of_the_claim_is_over_and_no_attempt_is_counted()
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("fence", First);
        await using var peer = new FakeSmtpPeer();
        var clock = new Clock();
        // 70 seconds gone before the session leaves 40; the fence is asked for after 45 of them, within the usual 60.
        var service = lab.Service(new SlowFence(DeliveryLab.Transport(peer), clock, 45), new SlowSigner(lab.Signer, clock, 70),
            clock);

        Assert.Equal(DispatchCycleResult.NotStarted, await service.RunOnceAsync(Ct));

        Assert.Empty(peer.Messages);
        Assert.Equal(("pending", 0, null), await lab.UnitAsync(message));
    }

    [Fact]
    public async Task A_unit_that_waits_too_long_for_the_signer_goes_back_without_being_counted()
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("signing", First);
        await using var peer = new FakeSmtpPeer();
        using var queue = new QueuedSigner(lab.CurrentSigner);
        var service = lab.Service(DeliveryLab.Transport(peer), queue, roomBudget: TimeSpan.FromSeconds(1));
        using (await queue.TurnAsync(Ct))
        {
            Assert.Equal(DispatchCycleResult.NotStarted, await service.RunOnceAsync(Ct));
            Assert.Equal(0, peer.Connections);
            Assert.Equal(("pending", 0, null), await lab.UnitAsync(message));
        }

        await lab.MakeDueAsync();
        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await service.RunOnceAsync(Ct));
        Assert.Equal(("sent", null, 1), await lab.MessageAsync(message));
    }

    [Fact]
    public async Task Once_the_application_stops_the_attempts_waiting_to_claim_claim_nothing()
    {
        await using var lab = await LabAsync();
        for (var i = 0; i < 3; i++) await lab.EnqueueAsync("stop-" + i, $"person{i}@example.org");
        await using var peer = new FakeSmtpPeer();
        var settings = new Dictionary<string, string?>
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
        };
        // The first claim waits on this lock, and the other attempts wait for their turn behind it.
        await using var database = new NpgsqlConnection(ScopedConnection);
        await database.OpenAsync();
        await using var block = await database.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand("LOCK TABLE email_outbox_deliveries IN EXCLUSIVE MODE", database, block))
            await command.ExecuteNonQueryAsync();
        await using var host = MakeFactory(Initial).WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            builder.ConfigureTestServices(services => services.AddSingleton(peer.Trust));
        });
        using var client = host.CreateClient();
        await UntilAsync(async () => await lab.ScalarAsync<long>("SELECT count(*) FROM pg_stat_activity " +
            "WHERE wait_event_type = 'Lock' AND query LIKE '%rystem_delivery_claim%'") == 1);
        await Task.Delay(500);

        var stopping = host.Services.GetServices<IHostedService>().OfType<OutboxDispatchHostedService>().Single().StopAsync(Ct);
        await Task.Delay(500);
        await block.CommitAsync();
        await stopping;

        // Only the claim that had started before the stop.
        Assert.Single(peer.Messages);
        Assert.Equal(2, await lab.ScalarAsync<long>(
            "SELECT count(*) FROM email_outbox_deliveries WHERE state = 'pending' AND attempts = 0"));
    }

    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!await condition())
        {
            Assert.False(deadline.IsCancellationRequested, "The expected state never came.");
            await Task.Delay(50);
        }
    }

    /// <summary>Time that passes when a test says so.</summary>
    private sealed class Clock : TimeProvider
    {
        private long skipped;
        public void Skip(int seconds) => Interlocked.Add(ref skipped, seconds * TimestampFrequency);
        public override long GetTimestamp() => base.GetTimestamp() + Interlocked.Read(ref skipped);
    }

    private sealed class SlowSigner(IOutboxDkimSigner signer, Clock clock, int seconds) : IOutboxDkimSigner
    {
        public Task<SignedOutboundEmail?> SignAsync(OutboxLease lease, OutboundEmail unsignedEmail, CancellationToken ct)
        {
            clock.Skip(seconds);
            return signer.SignAsync(lease, unsignedEmail, ct);
        }
    }

    /// <summary>A session that takes long to reach the point where the handoff is recorded.</summary>
    private sealed class SlowFence(IDeliveryTransport transport, Clock clock, int seconds) : IDeliveryTransport
    {
        public Task<DeliveryResult> DeliverAsync(DeliveryRequest request,
            Func<CancellationToken, Task<HandoffGrant?>> beginHandoff, CancellationToken ct) =>
            transport.DeliverAsync(request, token =>
            {
                clock.Skip(seconds);
                return beginHandoff(token);
            }, ct);
    }
}
