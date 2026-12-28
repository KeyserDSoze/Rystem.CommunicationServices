using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Rystem.CommunicationServices.Business.Marketplace;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Marketplace;

/// <summary>Usage accepted before a suspension or cancellation, which the hub takes for a short while
/// (013-AC-24 to AC-28).</summary>
public sealed partial class MarketplaceCycleTests
{
    private Task UsageAtAsync(string instant, int quantity) => Execute($"""
        INSERT INTO marketplace_usage(tenant_id,message_id,meter,quantity,accepted_at)
        VALUES ('{organization}',gen_random_uuid(),'email',{quantity},{instant})
        """);

    private readonly DateTimeOffset anchor = UsageClock.Anchor(DateTimeOffset.UtcNow);

    private string Ago(int minutes) => $"'{anchor.UtcDateTime.AddMinutes(-minutes):O}'::timestamptz";

    private Task UsageAgoAsync(int minutes, int quantity) => UsageAtAsync(Ago(minutes), quantity);

    /// <summary>Without a time it stops now, after whatever usage is there.</summary>
    private Task StopAsync(string state, int minutesAgo = 0) => Execute($"""
        UPDATE marketplace_subscriptions SET state='{state}',
            state_at={(minutesAgo == 0 ? "clock_timestamp()" : Ago(minutesAgo))}, status_due=NULL, confirm_due=NULL
        """);

    private async Task DrainAsync()
    {
        for (var call = 0; call < 25; call++)
            if (await cycles.ReportAsync(Ct) is null) return;
        Assert.Fail("Reporting does not end.");
    }

    /// <summary>The hub's own rule: usage from before the instant it recorded is taken, the rest refused.</summary>
    private void HubTakesUsageBefore(DateTimeOffset stop) => hub.Answer = call =>
    {
        using var body = JsonDocument.Parse(call.Body);
        return Task.FromResult(body.RootElement.GetProperty("occurredAt").GetDateTimeOffset() < stop
            ? (202, Accepted) : (409, FakeHub.Error("subscription_not_active")));
    };

    private async Task<string> ReportedAndLostAsync() => (string)(await Scalar("""
        SELECT COALESCE(sum(quantity) FILTER (WHERE reported_at IS NOT NULL),0)||':'||
            COALESCE(sum(quantity) FILTER (WHERE lost_at IS NOT NULL),0)||':'||
            COALESCE(sum(quantity) FILTER (WHERE reported_at IS NULL AND lost_at IS NULL),0)
        FROM marketplace_usage_batches
        """))!;

    [Fact]
    public async Task A_batch_never_mixes_two_UTC_days()
    {
        await ActivateAsync();
        await UsageAtAsync("date_trunc('day',clock_timestamp(),'UTC')-interval '1 minute'", 3);
        await UsageAtAsync("date_trunc('day',clock_timestamp(),'UTC')", 4);
        hub.Always(202, Accepted);

        await DrainAsync();

        Assert.Equal(["email_sent:3", "email_sent:4"], hub.Calls.Select(Sent));
        var instants = hub.Calls.Select(x => JsonDocument.Parse(x.Body).RootElement.GetProperty("occurredAt")
            .GetDateTimeOffset().UtcDateTime.Date).ToArray();
        Assert.Equal(instants[1].AddDays(-1), instants[0]);
    }

    [Theory]
    [InlineData("suspended")]
    [InlineData("unsubscribed")]
    public async Task A_batch_never_holds_usage_from_both_sides_of_the_stop(string state)
    {
        await ActivateAsync();
        await UsageAgoAsync(20, 3);
        await UsageAgoAsync(2, 4);
        await StopAsync(state, 10);
        hub.Always(202, Accepted);

        await DrainAsync();

        Assert.Equal(["email_sent:3", "email_sent:4"], hub.Calls.Select(Sent));
    }

    [Fact]
    public async Task The_instant_of_reconciliation_cuts_batches_where_it_is_earlier_than_what_the_platform_saw()
    {
        await ActivateAsync();
        await UsageAgoAsync(20, 3);
        await UsageAgoAsync(5, 4);
        await StopAsync("unsubscribed");
        hub.Always(200, FakeHub.Reconciliation(endedAt: anchor.AddMinutes(-10)));
        Assert.True(await cycles.ReadUsageAsync(Ct));
        hub.Always(202, Accepted);

        await DrainAsync();

        Assert.Equal(["email_sent:3", "email_sent:4"], hub.Calls.Where(x => x.Method == "POST").Select(Sent));
    }

    [Fact]
    public async Task A_stop_makes_waiting_reports_due_at_once_and_sends_them_before_others()
    {
        await Deliver(HubWebhook.Landing("sub-2", Guid.NewGuid(), Guid.NewGuid(), "Fabrikam"));
        await ActivateAsync();
        await UsageAsync(3);
        hub.Always(500, "");
        // Failed once: due again only after a while.
        Assert.Equal(ReportOutcome.Failed, await cycles.ReportAsync(Ct));
        await Execute("""
            INSERT INTO marketplace_usage(tenant_id,message_id,meter,quantity,accepted_at)
            SELECT tenant_id,gen_random_uuid(),'email',7,clock_timestamp()-interval '1 hour'
            FROM marketplace_subscriptions WHERE subscription_id='sub-2'
            """);
        var stopped = DateTimeOffset.UtcNow;
        await Deliver(HubWebhook.Event("subscription.unsubscribed", "sub-1", stopped));
        hub.Always(202, Accepted);

        Assert.Equal(ReportOutcome.Reported, await cycles.ReportAsync(Ct));

        using var body = JsonDocument.Parse(hub.Calls.Last().Body);
        Assert.Equal("sub-1", body.RootElement.GetProperty("subscriptionId").GetString());
        Assert.InRange((DateTime)(await Scalar(
            "SELECT stopped_at FROM marketplace_subscriptions WHERE subscription_id='sub-1'"))!,
            stopped.UtcDateTime.AddSeconds(-1), stopped.UtcDateTime.AddSeconds(1));
    }

    [Fact]
    public async Task A_refused_batch_is_split_by_time_so_that_what_came_before_the_stop_is_billed()
    {
        await ActivateAsync();
        // The hub cancelled earlier than the platform learnt it, between the second and the third.
        foreach (var (minutes, quantity) in new[] { (20, 1), (15, 2), (10, 4), (5, 8) }) await UsageAgoAsync(minutes, quantity);
        await StopAsync("unsubscribed");
        HubTakesUsageBefore(anchor.AddMinutes(-12));

        await DrainAsync();

        Assert.Equal("3:12:0", await ReportedAndLostAsync());
        Assert.InRange(hub.Calls.Count, 3, 5);
    }

    [Fact]
    public async Task When_the_oldest_usage_is_refused_what_came_after_it_is_set_aside_without_more_calls()
    {
        await ActivateAsync();
        for (var minutes = 16; minutes > 8; minutes--) await UsageAgoAsync(minutes, 1);
        await StopAsync("unsubscribed");
        hub.Always(409, FakeHub.Error("subscription_not_active"));

        await DrainAsync();

        Assert.Equal("0:8:0", await ReportedAndLostAsync());
        Assert.Equal(4, hub.Calls.Count);
    }

    [Fact]
    public async Task Refused_usage_that_is_too_old_does_not_take_younger_usage_with_it()
    {
        await ActivateAsync();
        await UsageAgoAsync(25 * 60, 2);
        await UsageAgoAsync(30, 5);
        await StopAsync("unsubscribed");
        HubAccepts24Hours();

        await DrainAsync();

        Assert.Equal("5:2:0", await ReportedAndLostAsync());

        void HubAccepts24Hours() => hub.Answer = call =>
        {
            using var body = JsonDocument.Parse(call.Body);
            return Task.FromResult(body.RootElement.GetProperty("occurredAt").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddHours(-24)
                ? (202, Accepted) : (409, FakeHub.Error("subscription_not_active")));
        };
    }

    [Fact]
    public async Task Refused_usage_of_a_suspended_subscription_waits_and_is_sent_after_the_reinstatement()
    {
        await ActivateAsync();
        await UsageAgoAsync(20, 3);
        await UsageAgoAsync(10, 4);
        await StopAsync("suspended");
        hub.Always(409, FakeHub.Error("subscription_not_active"));

        await DrainAsync();

        Assert.Equal("0:0:7", await ReportedAndLostAsync());
        Assert.Equal(true, await Scalar(
            "SELECT bool_and(due_at > clock_timestamp()+interval '59 minutes') FROM marketplace_usage_batches"));
        hub.Always(202, Accepted);
        await Deliver(HubWebhook.Event("subscription.reinstated", "sub-1"));
        await DrainAsync();
        Assert.Equal("7:0:0", await ReportedAndLostAsync());
        Assert.Equal(true, await Scalar("SELECT stopped_at IS NULL FROM marketplace_subscriptions"));
    }

    [Fact]
    public async Task Usage_the_hub_will_never_take_is_kept_as_not_billed_and_shown_to_the_operator()
    {
        await ActivateAsync();
        await UsageAsync(3);
        await StopAsync("unsubscribed");
        hub.Always(409, FakeHub.Error("subscription_not_active"));

        Assert.Equal(ReportOutcome.Inactive, await cycles.ReportAsync(Ct));

        Assert.Equal("0:3:0", await ReportedAndLostAsync());
        await Execute("UPDATE marketplace_usage_batches SET due_at=clock_timestamp()");
        Assert.Null(await cycles.ReportAsync(Ct));
        await Execute("UPDATE administrators SET must_change_password=false WHERE is_bootstrap");
        var overview = (string)(await Scalar("""
            SELECT rystem_platform_marketplace_overview(tenant_id,id,version)::text FROM administrators WHERE is_bootstrap
            """))!;
        using var document = JsonDocument.Parse(overview);
        var row = document.RootElement.EnumerateArray().Single();
        Assert.True(row.TryGetProperty("lost", out var lost), overview);
        Assert.Equal(("email", 3), (lost[0].GetProperty("meter").GetString(), lost[0].GetProperty("units").GetInt32()));
        Assert.Equal(0, row.GetProperty("pending").GetArrayLength());
        var view = (await host.Services.GetRequiredService<IMarketplaceViewStore>().FindAsync(organization, Ct))!;
        Assert.Equal(0, view.Meters.Sum(x => x.PendingUnits));
    }

    [Fact]
    public async Task After_a_cancellation_a_passing_failure_is_tried_again_within_a_minute()
    {
        await ActivateAsync();
        await UsageAsync(3);
        await StopAsync("unsubscribed");
        hub.Always(500, "");

        for (var attempt = 0; attempt < 8; attempt++)
        {
            await Execute("UPDATE marketplace_usage_batches SET due_at=clock_timestamp()");
            Assert.Equal(ReportOutcome.Failed, await cycles.ReportAsync(Ct));
        }

        Assert.Equal(true, await Scalar("SELECT due_at <= clock_timestamp()+interval '1 minute' FROM marketplace_usage_batches"));
        await Execute("UPDATE marketplace_usage_batches SET occurred_at=clock_timestamp()-interval '25 hours', due_at=clock_timestamp()");
        Assert.Equal(ReportOutcome.Failed, await cycles.ReportAsync(Ct));
        Assert.Equal(true, await Scalar(
            "SELECT due_at > clock_timestamp()+interval '59 minutes' AND lost_at IS NULL FROM marketplace_usage_batches"));
    }

    [Fact]
    public async Task What_was_billed_late_is_shown_and_an_older_hub_shows_nothing()
    {
        await ActivateAsync();
        var store = host.Services.GetRequiredService<IMarketplaceViewStore>();
        hub.Always(200, FakeHub.Reconciliation());
        await cycles.ReadUsageAsync(Ct);
        Assert.Equal(12.5m, (await store.FindAsync(organization, Ct))!.Days[0].UsageEvent!.LatePau);

        hub.Always(200, FakeHub.Reconciliation().Replace("\"latePau\":12.5,", "", StringComparison.Ordinal));
        await Due("usage_read_due");
        await cycles.ReadUsageAsync(Ct);

        Assert.Null((await store.FindAsync(organization, Ct))!.Days[0].UsageEvent!.LatePau);
    }

    [Fact]
    public async Task Usage_from_before_a_suspension_and_from_after_the_reinstatement_is_not_mixed()
    {
        await ActivateAsync();
        await UsageAgoAsync(20, 3);
        await StopAsync("suspended", 10);
        await Execute($"UPDATE marketplace_subscriptions SET state='active', state_at={Ago(5)}");
        await UsageAgoAsync(2, 4);
        hub.Always(202, Accepted);

        await DrainAsync();

        Assert.Equal(["email_sent:3", "email_sent:4"], hub.Calls.Select(Sent));
    }

    [Fact]
    public async Task A_report_refused_for_its_age_does_not_set_aside_the_younger_batches()
    {
        await ActivateAsync();
        hub.Always(500, "");
        await UsageAgoAsync(25 * 60, 2);
        Assert.Equal(ReportOutcome.Failed, await cycles.ReportAsync(Ct));
        await UsageAgoAsync(30, 5);
        Assert.Equal(ReportOutcome.Failed, await cycles.ReportAsync(Ct));
        await StopAsync("unsubscribed");
        await Execute("UPDATE marketplace_usage_batches SET due_at=clock_timestamp()-interval '1 second' WHERE quantity=2");
        hub.Answer = call =>
        {
            using var body = JsonDocument.Parse(call.Body);
            return Task.FromResult(body.RootElement.GetProperty("occurredAt").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddHours(-24)
                ? (202, Accepted) : (409, FakeHub.Error("subscription_not_active")));
        };

        await DrainAsync();

        Assert.Equal("5:2:0", await ReportedAndLostAsync());
    }

    [Theory]
    [InlineData("suspended", 0, 30, "0:0:2")]
    [InlineData("unsubscribed", 0, 30, "0:2:0")]
    [InlineData("unsubscribed", 21, 22, "0:2:0")]
    public async Task A_refused_report_that_no_part_could_pass_is_not_split(string state, int stoppedHoursAgo,
        int acceptedHoursAgo, string expected)
    {
        await ActivateAsync();
        // Two instants a second apart, older than the hub takes or cancelled longer ago than its window.
        await UsageAtAsync($"clock_timestamp()-interval '{acceptedHoursAgo} hours'", 1);
        await UsageAtAsync($"clock_timestamp()-interval '{acceptedHoursAgo} hours'+interval '1 second'", 1);
        await StopAsync(state, stoppedHoursAgo * 60);
        hub.Always(409, FakeHub.Error("subscription_not_active"));

        await DrainAsync();

        Assert.Equal(expected, await ReportedAndLostAsync());
        Assert.Single(hub.Calls);
    }

    [Fact]
    public async Task A_report_already_sent_once_is_not_set_aside_without_asking_the_hub()
    {
        await ActivateAsync();
        hub.Always(500, "");
        await UsageAgoAsync(20, 3);
        Assert.Equal(ReportOutcome.Failed, await cycles.ReportAsync(Ct));
        await UsageAgoAsync(10, 4);
        // The hub may have it although its answer was lost.
        Assert.Equal(ReportOutcome.Failed, await cycles.ReportAsync(Ct));
        await StopAsync("unsubscribed");
        await Execute("UPDATE marketplace_usage_batches SET due_at=clock_timestamp()+interval '1 hour' WHERE quantity=4");
        hub.Always(409, FakeHub.Error("subscription_not_active"));

        await DrainAsync();

        Assert.Equal("0:3:4", await ReportedAndLostAsync());
    }

    [Fact]
    public async Task Only_a_conflict_is_a_definitive_refusal()
    {
        await ActivateAsync();
        await UsageAsync(3);
        await StopAsync("unsubscribed");
        hub.Always(500, FakeHub.Error("subscription_not_active"));

        Assert.Equal(ReportOutcome.Failed, await cycles.ReportAsync(Ct));

        Assert.Equal("0:0:3", await ReportedAndLostAsync());
    }
}
