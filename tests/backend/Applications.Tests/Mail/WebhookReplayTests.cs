using Rystem.CommunicationServices.Business.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Sending again one delivery or a time window, once each, one replay at a time and within bounds
/// (003-FR-020, 003-AC-09, 003-AC-10).</summary>
[Collection("DKIM signing")]
public sealed class WebhookReplayTests : PostgresHostFixture
{
    private static CancellationToken Ct => CancellationToken.None;
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);
    private static DateTimeOffset Past => DateTimeOffset.UtcNow.AddHours(-1);
    private static DateTimeOffset Future => DateTimeOffset.UtcNow.AddHours(1);

    private Task<WebhookLab> LabAsync() => WebhookLab.CreateAsync(ScopedConnection, schema);

    private static async Task DrainAsync(WebhookLab hooks, int status = 204)
    {
        for (var claimed = await hooks.Deliveries.ClaimAsync(Lease, 100, Ct); claimed.Count > 0;
            claimed = await hooks.Deliveries.ClaimAsync(Lease, 100, Ct))
            foreach (var one in claimed)
                await hooks.Deliveries.CompleteAsync(one, status, TimeSpan.Zero,
                    status < 300 ? null : WebhookFailure.Status, null, Ct);
    }

    private static Task<IReadOnlyList<WebhookDelivery>> ListAsync(WebhookLab hooks, Guid id, string? state = null,
        Guid? before = null, int limit = 100) => hooks.Endpoints.DeliveriesAsync(hooks.Actor, id, state, before, limit, Ct);

    [Fact]
    public async Task A_failed_delivery_is_queued_again_for_the_same_event()
    {
        await using var hooks = await LabAsync();
        var (id, _) = await hooks.EndpointAsync();
        await hooks.EventAsync();
        await DrainAsync(hooks, 500);
        var failed = Assert.Single(await ListAsync(hooks, id, "failed"));

        Assert.Equal(WebhookOutcome.Done, await hooks.Service.RedeliverAsync(hooks.Actor, id, failed.Id, Ct));
        Assert.Equal(WebhookOutcome.Busy, await hooks.Service.RedeliverAsync(hooks.Actor, id, failed.Id, Ct));
        var queued = Assert.Single(await ListAsync(hooks, id, "pending"));
        Assert.Equal((failed.EventId, failed.Type, 0), (queued.EventId, queued.Type, queued.Attempts));
        Assert.Equal(WebhookOutcome.Busy, await hooks.Service.RedeliverAsync(hooks.Actor, id, queued.Id, Ct));
        var claimed = Assert.Single(await hooks.Deliveries.ClaimAsync(Lease, 10, Ct));
        Assert.Equal(failed.EventId, claimed.EventId);
        await hooks.Deliveries.CompleteAsync(claimed, 204, TimeSpan.Zero, null, null, Ct);

        // A delivery that succeeded may be asked for again too.
        Assert.Equal(WebhookOutcome.Done, await hooks.Service.RedeliverAsync(hooks.Actor, id, claimed.DeliveryId, Ct));
        Assert.Equal(WebhookOutcome.NotFound, await hooks.Service.RedeliverAsync(hooks.Actor, id, Guid.NewGuid(), Ct));
        await hooks.Lab.ExecuteAsync("DELETE FROM email_events");
        await hooks.Lab.ExecuteAsync("UPDATE email_webhook_deliveries SET state='failed' WHERE state='pending'");
        Assert.Equal(WebhookOutcome.NotFound, await hooks.Service.RedeliverAsync(hooks.Actor, id, failed.Id, Ct));
    }

    [Fact]
    public async Task A_test_is_not_sent_again_and_an_endpoint_that_is_not_active_gets_nothing_again()
    {
        await using var hooks = await LabAsync();
        var (id, _) = await hooks.EndpointAsync();
        await hooks.EventAsync();
        await hooks.Service.TestAsync(hooks.Actor, id, Ct);
        await DrainAsync(hooks);
        var listed = await ListAsync(hooks, id);
        var test = Assert.Single(listed, x => x.Type == "webhook.test");
        var mail = Assert.Single(listed, x => x.Type == "email.relayed");

        Assert.Equal(WebhookOutcome.Invalid, await hooks.Service.RedeliverAsync(hooks.Actor, id, test.Id, Ct));
        await hooks.Service.SetEnabledAsync(hooks.Actor, id, false, 1, Ct);
        Assert.Equal(WebhookOutcome.Inactive, await hooks.Service.RedeliverAsync(hooks.Actor, id, mail.Id, Ct));
        Assert.Equal(WebhookOutcome.Inactive, (await hooks.Service.ReplayAsync(hooks.Actor, id, Past, Future, null, Ct)).Outcome);
    }

    [Fact]
    public async Task A_window_is_replayed_once_for_each_matching_event_and_one_replay_at_a_time()
    {
        await using var hooks = await LabAsync();
        await hooks.EventAsync("email.bounced");
        await hooks.EventAsync("email.relayed");
        await hooks.EventAsync("email.delivered");
        // Created after the events: only a replay brings them.
        var (id, _) = await hooks.EndpointAsync(types: ["email.bounced", "email.relayed"]);
        await hooks.EventAsync("email.bounced");

        var replay = await hooks.Service.ReplayAsync(hooks.Actor, id, Past, Future, null, Ct);

        // The one still waiting from the live event is not queued twice.
        Assert.Equal((WebhookOutcome.Done, 2), replay);
        Assert.Equal(3, (await ListAsync(hooks, id)).Count);
        Assert.Equal(2, (await ListAsync(hooks, id)).Count(x => x.Replayed));
        Assert.Equal(WebhookOutcome.Busy, (await hooks.Service.ReplayAsync(hooks.Actor, id, Past, Future, null, Ct)).Outcome);
        // New events go first.
        var claimed = await hooks.Deliveries.ClaimAsync(Lease, 1, Ct);
        Assert.Equal((await ListAsync(hooks, id)).Single(x => !x.Replayed).Id, Assert.Single(claimed).DeliveryId);
        await hooks.Deliveries.CompleteAsync(claimed[0], 204, TimeSpan.Zero, null, null, Ct);
        await DrainAsync(hooks);

        Assert.Equal((WebhookOutcome.Done, 2), await hooks.Service.ReplayAsync(hooks.Actor, id, Past, Future, ["email.bounced"], Ct));
        await DrainAsync(hooks);
        Assert.Equal((WebhookOutcome.Done, 0), await hooks.Service.ReplayAsync(hooks.Actor, id, Past, Future, ["email.delivered"], Ct));
        Assert.Equal((WebhookOutcome.Done, 0), await hooks.Service.ReplayAsync(hooks.Actor, id, Past.AddHours(-2), Past, null, Ct));
    }

    [Fact]
    public async Task A_replay_is_bounded_and_so_are_the_requests()
    {
        await using var hooks = await LabAsync();
        var (id, _) = await hooks.EndpointAsync();
        Assert.Equal(WebhookOutcome.Invalid, (await hooks.Service.ReplayAsync(hooks.Actor, id, Future, Past, null, Ct)).Outcome);
        var instant = Past;
        Assert.Equal(WebhookOutcome.Invalid, (await hooks.Service.ReplayAsync(hooks.Actor, id, instant, instant, null, Ct)).Outcome);
        Assert.Equal(WebhookOutcome.Invalid,
            (await hooks.Service.ReplayAsync(hooks.Actor, id, Past, Future, ["email.opened"], Ct)).Outcome);
        await hooks.Lab.ExecuteAsync($"""
            INSERT INTO email_events(tenant_id,type,message_id,sequence,dedupe_key)
            SELECT '{hooks.Lab.TenantId}','email.relayed',gen_random_uuid(),1,'bulk'||n FROM generate_series(1,10001) n
            """);

        Assert.Equal((WebhookOutcome.TooLarge, 0), await hooks.Service.ReplayAsync(hooks.Actor, id, Past, Future, null, Ct));
        Assert.Equal(0, await hooks.CountAsync("true"));
        await hooks.Lab.ExecuteAsync("DELETE FROM email_events WHERE dedupe_key='bulk10001'");
        Assert.Equal((WebhookOutcome.Done, 10000), await hooks.Service.ReplayAsync(hooks.Actor, id, Past, Future, null, Ct));

        // The replay attempts above count too: after ten in a minute the organization is told to wait.
        var outcomes = new List<WebhookOutcome>();
        for (var i = 0; i < 12; i++) outcomes.Add(await hooks.Service.TestAsync(hooks.Actor, id, Ct));
        Assert.Equal(WebhookOutcome.TooMany, outcomes[^1]);
        Assert.Equal(WebhookOutcome.Done, outcomes[0]);
    }

    [Fact]
    public async Task Tests_resends_and_replays_are_counted_for_the_organization_not_for_each_webhook()
    {
        await using var hooks = await LabAsync();
        var (first, _) = await hooks.EndpointAsync();
        var (second, _) = await hooks.EndpointAsync($"https://{WebhookLab.Public}/b");
        for (var i = 0; i < 10; i++) Assert.Equal(WebhookOutcome.Done, await hooks.Service.TestAsync(hooks.Actor, first, Ct));

        Assert.Equal(WebhookOutcome.TooMany, await hooks.Service.TestAsync(hooks.Actor, second, Ct));
        await hooks.Service.DeleteAsync(hooks.Actor, first, 1, Ct);
        var (third, _) = await hooks.EndpointAsync();
        Assert.Equal(WebhookOutcome.TooMany, await hooks.Service.TestAsync(hooks.Actor, third, Ct));
        var other = await hooks.OtherOrganizationAsync();
        var (theirs, _) = await hooks.EndpointAsync(actor: other);
        Assert.Equal(WebhookOutcome.Done, await hooks.Service.TestAsync(other, theirs, Ct));
    }

    /// <summary>What an administrator can do over and over after a replay: drop what was queued and start again.</summary>
    private static async Task DropAsync(WebhookLab hooks, Guid id)
    {
        var version = (await hooks.ReadAsync(id)).Version;
        await hooks.Service.SetEnabledAsync(hooks.Actor, id, false, version, Ct);
        await hooks.Service.SetEnabledAsync(hooks.Actor, id, true, version + 1, Ct);
        await hooks.ActivateAsync(id);
    }

    [Fact]
    public async Task What_a_disable_drops_of_a_replay_leaves_no_rows()
    {
        await using var hooks = await LabAsync();
        await hooks.EventAsync();
        await hooks.EventAsync();
        var (id, _) = await hooks.EndpointAsync();
        await hooks.EventAsync();
        Assert.Equal((WebhookOutcome.Done, 2), await hooks.Service.ReplayAsync(hooks.Actor, id, Past, Future, null, Ct));
        foreach (var one in await hooks.Deliveries.ClaimAsync(Lease, 100, Ct))
            await hooks.Deliveries.CompleteAsync(one, 500, TimeSpan.Zero, WebhookFailure.Status, TimeSpan.FromMinutes(5), Ct);

        await hooks.Service.SetEnabledAsync(hooks.Actor, id, false, 1, Ct);

        var kept = Assert.Single(await ListAsync(hooks, id));
        Assert.Equal(("cancelled", false, 1), (kept.State, kept.Replayed, kept.Attempts));
        Assert.Equal(1, await hooks.Lab.ScalarAsync<long>("SELECT count(*) FROM email_webhook_attempts"));
    }

    [Fact]
    public async Task A_replayed_delivery_whose_event_is_gone_leaves_no_row()
    {
        await using var hooks = await LabAsync();
        await hooks.EventAsync();
        var (id, _) = await hooks.EndpointAsync();
        Assert.Equal((WebhookOutcome.Done, 1), await hooks.Service.ReplayAsync(hooks.Actor, id, Past, Future, null, Ct));
        await hooks.Lab.ExecuteAsync("DELETE FROM email_events");

        Assert.Empty(await hooks.Deliveries.ClaimAsync(Lease, 100, Ct));

        Assert.Equal(0, await hooks.CountAsync("true"));
    }

    [Fact]
    public async Task Replays_queue_at_most_50000_deliveries_a_day_for_an_organization()
    {
        await using var hooks = await LabAsync();
        var (id, _) = await hooks.EndpointAsync();
        await hooks.Lab.ExecuteAsync($"""
            INSERT INTO email_events(tenant_id,type,message_id,sequence,dedupe_key)
            SELECT '{hooks.Lab.TenantId}',CASE WHEN n=1 THEN 'email.bounced' ELSE 'email.relayed' END,gen_random_uuid(),1,
                'bulk'||n FROM generate_series(1,10000) n
            """);
        Task<(WebhookOutcome, int)> ReplayAsync(Guid endpoint, params string[] types) =>
            hooks.Service.ReplayAsync(hooks.Actor, endpoint, Past, Future, types.Length == 0 ? null : types, Ct);
        Task FinishAsync() => hooks.Lab.ExecuteAsync(
            "UPDATE email_webhook_deliveries SET state='succeeded',completed_at=clock_timestamp() WHERE state='pending'");

        for (var i = 0; i < 4; i++)
        {
            Assert.Equal((WebhookOutcome.Done, 10000), await ReplayAsync(id));
            await DropAsync(hooks, id);
        }
        Assert.Equal(0, await hooks.CountAsync("true"));
        Assert.Equal((WebhookOutcome.Done, 9999), await ReplayAsync(id, "email.relayed"));
        await DropAsync(hooks, id);
        // Whole or nothing: what is left of the day does not take part of a period.
        Assert.Equal((WebhookOutcome.ReplayQuota, 0), await ReplayAsync(id));
        Assert.Equal((WebhookOutcome.Done, 1), await ReplayAsync(id, "email.bounced"));
        await FinishAsync();
        Assert.Equal((WebhookOutcome.ReplayQuota, 0), await ReplayAsync(id, "email.bounced"));

        // A new webhook shares the day, another organization does not, and one delivery sent again is no replay.
        await hooks.Service.DeleteAsync(hooks.Actor, id, (await hooks.ReadAsync(id)).Version, Ct);
        var (next, _) = await hooks.EndpointAsync();
        Assert.Equal((WebhookOutcome.ReplayQuota, 0), await ReplayAsync(next, "email.bounced"));
        var other = await hooks.OtherOrganizationAsync();
        var (theirs, _) = await hooks.EndpointAsync(actor: other);
        await hooks.EventAsync(tenant: other.TenantId);
        await hooks.EventAsync();
        await FinishAsync();
        Assert.Equal((WebhookOutcome.Done, 1), await hooks.Service.ReplayAsync(other, theirs, Past, Future, null, Ct));
        var sent = Assert.Single(await ListAsync(hooks, next));
        Assert.Equal(WebhookOutcome.Done, await hooks.Service.RedeliverAsync(hooks.Actor, next, sent.Id, Ct));

        await hooks.Lab.ExecuteAsync("UPDATE email_webhook_limits SET replay_since=replay_since - interval '25 hours', "
            + "actions_since=actions_since - interval '61 seconds'");
        Assert.Equal((WebhookOutcome.Done, 1), await ReplayAsync(next, "email.bounced"));
    }

    [Fact]
    public async Task Deliveries_are_listed_page_by_page_newest_first()
    {
        await using var hooks = await LabAsync();
        var (id, _) = await hooks.EndpointAsync();
        for (var i = 0; i < 5; i++) await hooks.EventAsync();

        var first = await ListAsync(hooks, id, limit: 2);
        var second = await ListAsync(hooks, id, before: first[^1].Id, limit: 2);
        var third = await ListAsync(hooks, id, before: second[^1].Id, limit: 2);

        var all = (await ListAsync(hooks, id)).Select(x => x.Id).ToArray();
        Assert.Equal(all, first.Concat(second).Concat(third).Select(x => x.Id));
        Assert.Equal((2, 2, 1), (first.Count, second.Count, third.Count));
        Assert.Empty(await ListAsync(hooks, id, "succeeded"));
    }
}
