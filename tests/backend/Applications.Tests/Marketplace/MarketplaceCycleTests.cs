using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rystem.CommunicationServices.Business.Marketplace;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Marketplace;

/// <summary>Confirming, reconciling and reporting against the hub (013-AC-06, AC-09, AC-13).</summary>
public sealed partial class MarketplaceCycleTests : PostgresHostFixture, IAsyncLifetime
{
    private readonly Guid buyerTenant = Guid.NewGuid(), buyer = Guid.NewGuid();
    private WebApplicationFactory<Program> host = null!;
    private HttpClient webhooks = null!;
    private FakeHub hub = null!;
    private MarketplaceCycles cycles = null!;
    private Guid organization;

    private static CancellationToken Ct => CancellationToken.None;
    private const string Accepted = """{"accepted":true,"status":"accepted_for_rating"}""";

    public new async Task InitializeAsync()
    {
        await base.InitializeAsync();
        hub = await FakeHub.StartAsync();
        host = MarketplaceHost.Create(MakeFactory(Initial), ScopedConnection,
            new() { ["Marketplace:HubUrl"] = hub.Url.ToString() });
        webhooks = Client(host);
        cycles = host.Services.GetRequiredService<MarketplaceCycles>();
        await Deliver(HubWebhook.Landing("sub-1", buyerTenant, buyer));
        organization = (Guid)(await Scalar("SELECT tenant_id FROM marketplace_subscriptions"))!;
    }

    public new async Task DisposeAsync()
    {
        webhooks?.Dispose();
        if (host is not null) await host.DisposeAsync();
        if (hub is not null) await hub.DisposeAsync();
        await base.DisposeAsync();
    }

    [Fact]
    public async Task The_webhook_is_answered_without_calling_the_hub()
    {
        Assert.Empty(hub.Calls);
        // Not yet due: the hub has to record the answer first.
        Assert.False(await cycles.ConfirmAsync(Ct));
        Assert.Empty(hub.Calls);
    }

    [Fact]
    public async Task Confirm_is_retried_until_the_hub_accepts_it()
    {
        hub.Always(202, """{"status":"deploying"}""");
        await Due("confirm_due");
        Assert.True(await cycles.ConfirmAsync(Ct));
        Assert.Equal("pending:t", await Scalar("""
            SELECT state||':'||(confirm_due>clock_timestamp())::text::char FROM marketplace_subscriptions
            """));
        Assert.False(await cycles.ConfirmAsync(Ct));

        hub.Always(200, """{"status":"active","subscriptionId":"sub-1","duplicate":false}""");
        await Due("confirm_due");
        Assert.True(await cycles.ConfirmAsync(Ct));

        Assert.Equal("active:t:t", await Scalar("""
            SELECT state||':'||(confirmed_at IS NOT NULL)::text::char||':'||(confirm_due IS NULL)::text::char
            FROM marketplace_subscriptions
            """));
        var call = hub.Calls.Last();
        Assert.Equal(("POST", "/api/public/marketplace/licenses/sub-1/confirm", "hub-api-key-0123456789", ""),
            (call.Method, call.Path, call.ApiKey, call.Body));
    }

    [Theory]
    [InlineData(404, "subscription_not_found")]
    [InlineData(409, "consent_required")]
    [InlineData(502, "activation_failed")]
    public async Task A_refused_confirm_keeps_the_purchase_pending_with_the_reason(int status, string code)
    {
        hub.Always(status, FakeHub.Error(code));
        await Due("confirm_due");

        Assert.True(await cycles.ConfirmAsync(Ct));

        Assert.Equal($"pending:{code}", await Scalar("SELECT state||':'||confirm_error FROM marketplace_subscriptions"));
    }

    [Theory]
    [InlineData("Unsubscribed", "inactive", "unsubscribed")]
    [InlineData("Suspended", "active", "suspended")]
    [InlineData("Subscribed", "active", "active")]
    [InlineData("PendingFulfillmentStart", "inactive", "pending")]
    public async Task The_status_of_the_hub_decides_even_when_no_event_arrived(string marketplace, string license, string state)
    {
        hub.Always(200, FakeHub.Status(marketplace, license, "enterprise", 1000, 1015));

        Assert.True(await cycles.ReconcileAsync(Ct));

        Assert.Equal($"{state}:enterprise", await Scalar("SELECT state||':'||plan_id FROM marketplace_subscriptions"));
        Assert.Equal(1015m, await Scalar("SELECT (allowances->0->>'usedQuantity')::numeric FROM marketplace_subscriptions"));
        var call = hub.Calls.Single();
        Assert.Equal(("GET", "/api/public/marketplace/licenses/status", "?subscriptionId=sub-1"),
            (call.Method, call.Path, call.Query));
        // Read again within five minutes, unless the subscription has ended.
        Assert.Equal(state == "unsubscribed" ? "f" : "t", await Scalar("""
            SELECT COALESCE(status_due BETWEEN clock_timestamp()+interval '1 minute'
                AND clock_timestamp()+interval '5 minutes', false)::text::char FROM marketplace_subscriptions
            """));
    }

    [Fact]
    public async Task An_unreachable_hub_keeps_the_last_known_state()
    {
        hub.Always(200, FakeHub.Status("Subscribed", "active"));
        await cycles.ReconcileAsync(Ct);
        hub.Always(500, "");
        await Due("status_due");

        Assert.True(await cycles.ReconcileAsync(Ct));

        Assert.Equal("active:http_500", await Scalar("SELECT state||':'||status_error FROM marketplace_subscriptions"));
    }

    [Fact]
    public async Task The_fee_the_hub_returns_is_kept_as_given_and_nothing_is_made_up_without_it()
    {
        const string Kept = """
            SELECT concat_ws('|', fee->>'accrual', fee->>'monthlyPau', fee->>'accruedPau', fee->>'periodStart',
                fee->>'periodEnd') FROM marketplace_subscriptions
            """;
        const string Given = "upfront_subscription_month|2900|0|2026-12-15T00:00:00+00:00|2027-01-15T00:00:00+00:00";
        hub.Always(200, FakeHub.Status("Subscribed", "active", fee: true));
        Assert.True(await cycles.ReconcileAsync(Ct));
        Assert.Equal(Given, await Scalar(Kept));

        // A read that fails says nothing about the fee.
        hub.Always(500, "");
        await Due("status_due");
        Assert.True(await cycles.ReconcileAsync(Ct));
        Assert.Equal(Given, await Scalar(Kept));

        // An older hub returns no fee.
        hub.Always(200, FakeHub.Status("Subscribed", "active"));
        await Due("status_due");
        Assert.True(await cycles.ReconcileAsync(Ct));
        Assert.Equal(true, await Scalar("SELECT fee IS NULL FROM marketplace_subscriptions"));
    }

    [Fact]
    public async Task A_status_read_before_an_event_is_discarded()
    {
        hub.Answer = async _ =>
        {
            await Deliver(HubWebhook.Event("subscription.suspended", "sub-1"));
            return (200, FakeHub.Status("Subscribed", "active"));
        };

        Assert.True(await cycles.ReconcileAsync(Ct));

        Assert.Equal("suspended:t", await Scalar("""
            SELECT state||':'||(status_due<=clock_timestamp())::text::char FROM marketplace_subscriptions
            """));
    }

    [Fact]
    public async Task Usage_is_reported_with_the_same_key_and_body_until_the_hub_has_it()
    {
        await ActivateAsync();
        await UsageAsync(3, 2);
        hub.Always(500, "");

        Assert.Equal(ReportOutcome.Failed, await cycles.ReportAsync(Ct));
        // Accepted after the batch was formed: it goes in the next one.
        await UsageAsync(4);
        hub.Always(202, """{"accepted":true,"status":"accepted_for_rating"}""");
        await Execute("UPDATE marketplace_usage_batches SET due_at=clock_timestamp()");
        Assert.Equal(ReportOutcome.Reported, await cycles.ReportAsync(Ct));
        Assert.Equal(ReportOutcome.Reported, await cycles.ReportAsync(Ct));
        Assert.Null(await cycles.ReportAsync(Ct));

        var calls = hub.Calls.ToArray();
        Assert.Equal(3, calls.Length);
        Assert.Equal((calls[0].IdempotencyKey, calls[0].Body), (calls[1].IdempotencyKey, calls[1].Body));
        Assert.NotEqual(calls[1].IdempotencyKey, calls[2].IdempotencyKey);
        Assert.Equal("/api/public/marketplace/usage/consumption", calls[0].Path);
        using var body = JsonDocument.Parse(calls[0].Body);
        Assert.Equal(["occurredAt", "quantity", "subscriptionId", "tagCode"],
            body.RootElement.EnumerateObject().Select(x => x.Name).Order());
        Assert.Equal("sub-1", body.RootElement.GetProperty("subscriptionId").GetString());
        Assert.Equal("email_sent", body.RootElement.GetProperty("tagCode").GetString());
        Assert.Equal(5, body.RootElement.GetProperty("quantity").GetInt32());
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM marketplace_usage_batches WHERE reported_at IS NULL"));
    }

    [Fact]
    public async Task A_refused_report_stops_sending_and_is_kept()
    {
        await ActivateAsync();
        await UsageAsync(3);
        hub.Always(409, FakeHub.Error("subscription_not_active"));

        Assert.Equal(ReportOutcome.Inactive, await cycles.ReportAsync(Ct));

        Assert.Equal("suspended:subscription_not_active:3", await Scalar("""
            SELECT m.state||':'||b.error||':'||b.quantity FROM marketplace_subscriptions m
            JOIN marketplace_usage_batches b ON b.subscription_id=m.subscription_id WHERE b.reported_at IS NULL
            """));
        // Reinstated: the kept batch is sent after all.
        hub.Always(202, Accepted);
        await Execute("UPDATE marketplace_usage_batches SET due_at=clock_timestamp()");
        Assert.Equal(ReportOutcome.Reported, await cycles.ReportAsync(Ct));
        Assert.Single(hub.Calls.Select(x => x.IdempotencyKey).Distinct());
    }

    [Fact]
    public async Task The_rate_limit_pauses_reporting_and_loses_nothing()
    {
        await ActivateAsync();
        await UsageAsync(1);
        hub.Always(429, FakeHub.Error("rate_limit_exceeded"));

        Assert.Equal(ReportOutcome.Throttled, await cycles.ReportAsync(Ct));

        Assert.Equal("rate_limit_exceeded", await Scalar("SELECT error FROM marketplace_usage_batches"));
    }

    [Fact]
    public async Task A_rate_limit_of_the_key_pauses_every_call()
    {
        await ActivateAsync();
        await UsageAsync(1);
        hub.Always(429, FakeHub.Error("rate_limit_exceeded"));
        Assert.Equal(ReportOutcome.Throttled, await cycles.ReportAsync(Ct));

        await Due("status_due");
        await Execute("UPDATE marketplace_usage_batches SET due_at=clock_timestamp()");
        Assert.Null(await cycles.ReportAsync(Ct));
        Assert.False(await cycles.ReconcileAsync(Ct));
        Assert.Single(hub.Calls);

        await Execute("UPDATE marketplace_hub_budget SET paused_until=clock_timestamp()");
        Assert.True(await cycles.ReconcileAsync(Ct));
        // A limited status read pauses the reports too.
        Assert.Null(await cycles.ReportAsync(Ct));
        Assert.Equal(2, hub.Calls.Count);
    }

    [Fact]
    public async Task A_busy_subscription_at_the_hub_pauses_nothing_else()
    {
        await ActivateAsync();
        await UsageAsync(1);
        hub.Always(429, FakeHub.Error("rate_limited"));

        Assert.Equal(ReportOutcome.Failed, await cycles.ReportAsync(Ct));

        await Due("status_due");
        Assert.True(await cycles.ReconcileAsync(Ct));
    }

    [Fact]
    public async Task Usage_leaves_part_of_the_call_budget_to_confirm_and_status()
    {
        await ActivateAsync();
        // Twelve calls left and no refill while the test runs: two are usage's, ten are kept back.
        await Execute("UPDATE marketplace_hub_budget SET tokens=12, refilled_at=clock_timestamp()+interval '1 hour'");
        await UsageAsync(1000, 1000, 1000, 1000);
        hub.Always(202, Accepted);

        Assert.Equal(ReportOutcome.Reported, await cycles.ReportAsync(Ct));
        Assert.Equal(ReportOutcome.Reported, await cycles.ReportAsync(Ct));
        Assert.Null(await cycles.ReportAsync(Ct));

        // What could not be sent is neither batched nor lost: it merges until there is room.
        Assert.Equal("2:2", await Scalar("""
            SELECT (SELECT count(*) FROM marketplace_usage_batches)||':'||
                (SELECT count(*) FROM marketplace_usage WHERE batch_id IS NULL)
            """));
        hub.Always(200, FakeHub.Status("Subscribed", "active"));
        await Due("status_due");
        Assert.True(await cycles.ReconcileAsync(Ct));

        await Execute("""
            UPDATE marketplace_hub_budget SET tokens=0;
            UPDATE marketplace_subscriptions SET state='pending', confirm_due=clock_timestamp(), status_due=clock_timestamp();
            """);
        Assert.False(await cycles.ReconcileAsync(Ct));
        Assert.False(await cycles.ConfirmAsync(Ct));
        Assert.Equal(3, hub.Calls.Count);
    }

    [Fact]
    public async Task The_call_budget_never_holds_more_than_a_burst_the_hub_accepts()
    {
        // Thirty saved up and four a second keep any minute below the hub's 300.
        await Execute("UPDATE marketplace_hub_budget SET tokens=0, refilled_at=clock_timestamp()-interval '1 hour'");

        Assert.InRange((long)(await Scalar("""
            SELECT count(*) FILTER (WHERE taken)
            FROM (SELECT rystem_marketplace_hub_take(0) AS taken FROM generate_series(1,200)) calls
            """))!, 30, 32);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>maintenance</html>")]
    [InlineData("{}")]
    [InlineData("""{"accepted":false}""")]
    public async Task An_answer_that_is_not_the_hubs_never_counts_as_reported(string body)
    {
        await ActivateAsync();
        await UsageAsync(3);
        hub.Always(200, body);

        Assert.Equal(ReportOutcome.Failed, await cycles.ReportAsync(Ct));

        Assert.Equal("invalid_response",
            await Scalar("SELECT error FROM marketplace_usage_batches WHERE reported_at IS NULL"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("""{"status":"deploying"}""")]
    public async Task Only_an_answer_that_says_active_confirms(string body)
    {
        hub.Always(200, body);
        await Due("confirm_due");

        Assert.True(await cycles.ConfirmAsync(Ct));

        Assert.Equal("pending:invalid_response",
            await Scalar("SELECT state||':'||confirm_error FROM marketplace_subscriptions"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    public async Task A_status_without_a_state_is_not_a_successful_read(string body)
    {
        hub.Always(200, body);

        Assert.True(await cycles.ReconcileAsync(Ct));

        Assert.Equal("t:invalid_response", await Scalar("""
            SELECT (status_checked_at IS NULL)::text::char||':'||status_error FROM marketplace_subscriptions
            """));
    }

    [Fact]
    public async Task Replicas_report_every_recipient_exactly_once()
    {
        await ActivateAsync();
        await Execute($"""
            INSERT INTO marketplace_usage(tenant_id,message_id,meter,quantity)
            SELECT '{organization}', gen_random_uuid(), 'email', 20 FROM generate_series(1,400)
            """);
        hub.Always(202, Accepted);

        await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            while (await cycles.ReportAsync(Ct) is not null) { }
        }));
        while (await cycles.ReportAsync(Ct) is not null) { }

        var sent = hub.Calls.Select(x => JsonDocument.Parse(x.Body).RootElement.GetProperty("quantity").GetInt32()).ToArray();
        Assert.Equal(8000, sent.Sum());
        Assert.All(sent, quantity => Assert.InRange(quantity, 1, 1000));
        Assert.Equal(hub.Calls.Count, hub.Calls.Select(x => x.IdempotencyKey).Distinct().Count());
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM marketplace_usage WHERE batch_id IS NULL"));
    }

    [Fact]
    public async Task The_workers_confirm_report_and_flush_when_they_stop()
    {
        // A hub that takes its time: nothing may be torn down while the last report is on its way.
        hub.Answer = async call =>
        {
            if (call.Path.EndsWith("/confirm")) return (200, """{"status":"active"}""");
            if (call.Path.EndsWith("/status")) return (200, FakeHub.Status("Subscribed", "active"));
            await Task.Delay(TimeSpan.FromSeconds(1));
            return (202, Accepted);
        };
        var working = MarketplaceHost.Create(MakeFactory(Initial), ScopedConnection,
            new() { ["Marketplace:HubUrl"] = hub.Url.ToString() }, workers: true);
        using (Client(working))
        {
            await Due("confirm_due");
            await Until("SELECT (state='active')::text FROM marketplace_subscriptions");
            await UsageAsync(1);
            await Until("SELECT (count(*)=1)::text FROM marketplace_usage_batches WHERE reported_at IS NOT NULL");
            await UsageAsync(2);
        }
        await working.DisposeAsync();

        Assert.Equal("1,2", await Scalar("""
            SELECT string_agg(quantity::text, ',' ORDER BY quantity) FROM marketplace_usage_batches
            WHERE reported_at IS NOT NULL
            """));
    }

    [Fact]
    public async Task A_report_in_flight_is_finished_when_the_host_stops()
    {
        await ActivateAsync();
        var sending = new TaskCompletionSource();
        hub.Answer = async call =>
        {
            if (!call.Path.EndsWith("/consumption")) return (404, "");
            sending.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(2));
            return (202, Accepted);
        };
        await UsageAsync(7);
        var working = MarketplaceHost.Create(MakeFactory(Initial), ScopedConnection,
            new() { ["Marketplace:HubUrl"] = hub.Url.ToString() }, workers: true);
        using (Client(working))
            await sending.Task.WaitAsync(TimeSpan.FromSeconds(60));
        await working.DisposeAsync();

        Assert.Equal(1L, await Scalar("""
            SELECT count(*) FROM marketplace_usage_batches WHERE reported_at IS NOT NULL AND quantity = 7
            """));
    }

    [Fact]
    public async Task A_batch_keeps_the_tag_configured_when_it_was_formed()
    {
        await ActivateAsync();
        await UsageAsync(3);
        hub.Always(500, "");
        Assert.Equal(ReportOutcome.Failed, await cycles.ReportAsync(Ct));
        await using var renamed = Configured(new() { ["Marketplace:Tags:Email"] = "mail_sent" });
        using var started = Client(renamed);
        var later = renamed.Services.GetRequiredService<MarketplaceCycles>();
        hub.Always(202, Accepted);
        await Execute("UPDATE marketplace_usage_batches SET due_at=clock_timestamp()");
        await UsageAsync(2);

        Assert.Equal(ReportOutcome.Reported, await later.ReportAsync(Ct));
        Assert.Equal(ReportOutcome.Reported, await later.ReportAsync(Ct));

        var calls = hub.Calls.ToArray();
        Assert.Equal(["email_sent:3", "email_sent:3", "mail_sent:2"], calls.Select(Sent));
        Assert.Equal((calls[0].IdempotencyKey, calls[0].Body), (calls[1].IdempotencyKey, calls[1].Body));
    }

    // Another billable item is a meter with a tag: nothing of the record or of the reports changes.
    [Fact]
    public async Task Each_meter_is_reported_under_its_own_tag_and_one_without_a_tag_waits()
    {
        await ActivateAsync();
        await UsageAsync(3);
        await Execute($"""
            INSERT INTO marketplace_usage(tenant_id,message_id,meter,quantity)
            SELECT tenant_id, message_id, 'other', 7 FROM marketplace_usage WHERE tenant_id='{organization}'
            """);
        hub.Always(202, Accepted);

        Assert.Equal(ReportOutcome.Reported, await cycles.ReportAsync(Ct));
        Assert.Null(await cycles.ReportAsync(Ct));
        Assert.Equal(7L, await Scalar("SELECT sum(quantity) FROM marketplace_usage WHERE batch_id IS NULL"));
        await using var configured = Configured(new() { ["Marketplace:Tags:other"] = "other_done" });
        using var started = Client(configured);
        Assert.Equal(ReportOutcome.Reported,
            await configured.Services.GetRequiredService<MarketplaceCycles>().ReportAsync(Ct));

        Assert.Equal(["email_sent:3", "other_done:7"], hub.Calls.Select(Sent));
    }

    [Fact]
    public async Task A_report_keeps_the_cost_the_hub_answered()
    {
        await ActivateAsync();
        await UsageAsync(3);
        hub.Always(202, """
            {"accepted":true,"status":"accepted_for_rating","ratedPau":30.1235,"includedQuantity":1,"billableQuantity":2,
             "remainingIncludedQuantity":0}
            """);

        Assert.Equal(ReportOutcome.Reported, await cycles.ReportAsync(Ct));

        Assert.Equal("30.1235:1:2:0", await Scalar("""
            SELECT rated_pau||':'||included_quantity||':'||billable_quantity||':'||remaining_quantity
            FROM marketplace_usage_batches
            """));
    }

    [Fact]
    public async Task A_cost_the_hub_does_not_give_stays_unknown()
    {
        await ActivateAsync();
        await UsageAsync(3);
        hub.Always(202, """{"accepted":true,"status":"duplicate","ratedPau":null}""");

        Assert.Equal(ReportOutcome.Reported, await cycles.ReportAsync(Ct));

        Assert.Equal(1L, await Scalar("""
            SELECT count(*) FROM marketplace_usage_batches WHERE reported_at IS NOT NULL AND rated_pau IS NULL
                AND included_quantity IS NULL AND billable_quantity IS NULL AND remaining_quantity IS NULL
            """));
    }

    [Fact]
    public async Task The_days_of_the_hub_are_read_and_kept_as_given()
    {
        await ActivateAsync();
        hub.Always(200, FakeHub.Reconciliation());

        Assert.True(await cycles.ReadUsageAsync(Ct));
        Assert.False(await cycles.ReadUsageAsync(Ct));

        var call = hub.Calls.Single();
        Assert.Equal(("GET", "/api/public/marketplace/usage/reconciliation", "?subscriptionId=sub-1"),
            (call.Method, call.Path, call.Query));
        Assert.Equal("30.1235:124:accepted:true:93.5483871:true", await Scalar("""
            SELECT (usage_days->1->'tags'->0->>'ratedPau')||':'||(usage_days->1->'usageEvent'->>'quantity')||':'||
                (usage_days->1->'usageEvent'->>'status')||':'||usage_billed::text||':'||
                (usage_days->1->'usageEvent'->>'feePau')||':'||
                -- Not rated is not zero.
                (usage_days->1->'tags'->1->>'ratedPau' IS NULL)::text
            FROM marketplace_subscriptions
            """));
        Assert.Equal("t:t", await Scalar("""
            SELECT (usage_read_at IS NOT NULL)::text::char||':'||
                (usage_read_due BETWEEN clock_timestamp()+interval '59 minutes' AND clock_timestamp()+interval '1 hour')::text::char
            FROM marketplace_subscriptions
            """));
    }

    // The hub says billed=false of every subscription that is not active, not only of a test or trial one.
    [Theory]
    [InlineData("Suspended")]
    [InlineData("Unsubscribed")]
    public async Task Whether_the_hub_bills_is_not_learnt_from_a_stopped_subscription(string marketplace)
    {
        await ActivateAsync();
        hub.Always(200, FakeHub.Reconciliation(billed: false, marketplace: marketplace));
        await cycles.ReadUsageAsync(Ct);
        Assert.Equal(true, await Scalar("SELECT usage_billed IS NULL FROM marketplace_subscriptions"));

        await Due("usage_read_due");
        hub.Always(200, FakeHub.Reconciliation());
        await cycles.ReadUsageAsync(Ct);
        await Due("usage_read_due");
        hub.Always(200, FakeHub.Reconciliation(billed: false, marketplace: marketplace));

        Assert.True(await cycles.ReadUsageAsync(Ct));

        Assert.Equal(true, await Scalar("SELECT usage_billed FROM marketplace_subscriptions"));
    }

    [Fact]
    public async Task The_days_are_read_again_soon_after_a_report()
    {
        await ActivateAsync();
        hub.Always(200, FakeHub.Reconciliation());
        await cycles.ReadUsageAsync(Ct);
        await UsageAsync(1);
        hub.Always(202, Accepted);

        await cycles.ReportAsync(Ct);

        Assert.Equal(true, await Scalar("""
            SELECT usage_read_due <= clock_timestamp()+interval '5 minutes' FROM marketplace_subscriptions
            """));
    }

    [Theory]
    [InlineData(500, "", "http_500")]
    [InlineData(200, "", "invalid_response")]
    [InlineData(200, "{}", "invalid_response")]
    [InlineData(200, """{"subscriptionId":"sub-2","days":[]}""", "invalid_response")]
    public async Task A_read_that_fails_keeps_the_days_and_is_tried_again_soon(int status, string body, string error)
    {
        await ActivateAsync();
        hub.Always(200, FakeHub.Reconciliation());
        await cycles.ReadUsageAsync(Ct);
        await Due("usage_read_due");
        hub.Always(status, body);

        Assert.True(await cycles.ReadUsageAsync(Ct));

        Assert.Equal($"2:{error}:t", await Scalar("""
            SELECT jsonb_array_length(usage_days)||':'||usage_read_error||':'||
                (usage_read_due <= clock_timestamp()+interval '5 minutes')::text::char
            FROM marketplace_subscriptions
            """));
    }

    [Fact]
    public async Task A_cancelled_subscription_is_read_once_a_day_and_a_pending_one_not_at_all()
    {
        Assert.False(await cycles.ReadUsageAsync(Ct));
        await Execute("UPDATE marketplace_subscriptions SET state='unsubscribed', status_due=NULL, confirm_due=NULL");
        hub.Always(200, FakeHub.Reconciliation());

        Assert.True(await cycles.ReadUsageAsync(Ct));

        Assert.Equal(true, await Scalar("""
            SELECT usage_read_due > clock_timestamp()+interval '23 hours' FROM marketplace_subscriptions
            """));
    }

    [Fact]
    public async Task Reading_the_days_waits_while_the_call_budget_is_short()
    {
        await ActivateAsync();
        await UsageAsync(1);
        await Execute("UPDATE marketplace_hub_budget SET tokens=15, refilled_at=clock_timestamp()+interval '1 hour'");
        hub.Always(202, Accepted);

        Assert.False(await cycles.ReadUsageAsync(Ct));
        Assert.Equal(ReportOutcome.Reported, await cycles.ReportAsync(Ct));
        Assert.Single(hub.Calls);
    }

    private static string Sent(FakeHub.Call call)
    {
        using var body = JsonDocument.Parse(call.Body);
        return body.RootElement.GetProperty("tagCode").GetString() + ":" + body.RootElement.GetProperty("quantity").GetInt32();
    }

    private WebApplicationFactory<Program> Configured(Dictionary<string, string?> settings)
    {
        settings["Marketplace:HubUrl"] = hub.Url.ToString();
        return MarketplaceHost.Create(MakeFactory(Initial), ScopedConnection, settings);
    }

    private async Task Until(string condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (await Scalar(condition) is not "true")
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, "Not reached: " + condition);
            await Task.Delay(100);
        }
    }

    [Fact]
    public async Task Old_reported_usage_is_purged_and_waiting_usage_never()
    {
        await ActivateAsync();
        await UsageAsync(1);
        hub.Always(202, Accepted);
        await cycles.ReportAsync(Ct);
        await UsageAsync(2);
        await Execute("""
            UPDATE marketplace_usage_batches SET reported_at=clock_timestamp()-interval '401 days';
            UPDATE marketplace_usage SET accepted_at=clock_timestamp()-interval '500 days';
            UPDATE marketplace_events SET received_at=clock_timestamp()-interval '401 days';
            """);

        await cycles.PurgeAsync(Ct);

        Assert.Equal("2:0:0", await Scalar("""
            SELECT (SELECT sum(quantity) FROM marketplace_usage)||':'||(SELECT count(*) FROM marketplace_usage_batches)
                ||':'||(SELECT count(*) FROM marketplace_events)
            """));
    }

    private async Task ActivateAsync()
    {
        await Execute("UPDATE marketplace_subscriptions SET state='active', confirm_due=NULL, status_due=NULL");
    }

    private Task UsageAsync(params int[] quantities) => Execute(string.Concat(quantities.Select(quantity => $"""
        INSERT INTO marketplace_usage(tenant_id,message_id,meter,quantity) VALUES ('{organization}','{Guid.NewGuid()}','email',{quantity});
        """)));

    private Task Due(string column) => Execute($"UPDATE marketplace_subscriptions SET {column}=clock_timestamp()");

    private async Task Deliver(HubWebhook webhook)
    {
        using var request = webhook.Request();
        using var response = await webhooks.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task Execute(string sql)
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<object?> Scalar(string sql)
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        return await command.ExecuteScalarAsync();
    }
}
