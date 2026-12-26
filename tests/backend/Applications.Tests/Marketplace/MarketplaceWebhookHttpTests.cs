using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Marketplace;

/// <summary>The hub's signed webhooks and the organizations they create (013-AC-01 to AC-08).</summary>
public sealed class MarketplaceWebhookHttpTests : PostgresHostFixture, IAsyncLifetime
{
    private const string Route = "/api/marketplace/webhook";
    private readonly Guid buyerTenant = Guid.NewGuid(), buyer = Guid.NewGuid();
    private WebApplicationFactory<Program> host = null!;
    private HttpClient hub = null!;

    public new async Task InitializeAsync()
    {
        await base.InitializeAsync();
        host = MarketplaceHost.Create(MakeFactory(Initial), ScopedConnection);
        hub = Client(host);
    }

    public new async Task DisposeAsync()
    {
        hub?.Dispose();
        if (host is not null) await host.DisposeAsync();
        await base.DisposeAsync();
    }

    private async Task<HttpStatusCode> Deliver(HubWebhook webhook, HttpClient? client = null)
    {
        using var request = webhook.Request();
        using var response = await (client ?? hub).SendAsync(request);
        return response.StatusCode;
    }

    [Fact]
    public async Task The_route_does_not_exist_unless_the_marketplace_is_enabled()
    {
        using var plain = Client(MakeFactory(Initial));
        Assert.Equal(HttpStatusCode.NotFound, await Deliver(HubWebhook.Landing("sub-1", buyerTenant, buyer), plain));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM marketplace_subscriptions"));
    }

    [Theory]
    [InlineData("Marketplace:WebhookKey", "short")]
    [InlineData("Marketplace:SigningSecret", "")]
    [InlineData("Marketplace:HubUrl", "")]
    [InlineData("Marketplace:HubUrl", "ftp://hub.invalid")]
    [InlineData("Marketplace:HubApiKey", "")]
    [InlineData("Marketplace:Entra:ClientId", "")]
    [InlineData("Marketplace:PortalUrl", "http://portal.invalid")]
    public async Task A_missing_or_weak_setting_stops_the_host(string key, string value)
    {
        await using var broken = MarketplaceHost.Create(MakeFactory(Initial), ScopedConnection,
            new() { [key] = value });
        Assert.ThrowsAny<Exception>(() => broken.CreateClient());
    }

    [Fact]
    public async Task A_request_that_is_not_the_hubs_changes_nothing()
    {
        var wrongKey = HubWebhook.Landing("sub-1", buyerTenant, buyer);
        wrongKey.ApiKey = HubWebhook.Key + "x";
        var wrongSecret = HubWebhook.Landing("sub-1", buyerTenant, buyer);
        wrongSecret.SigningSecret = HubWebhook.Secret + "x";
        var stale = HubWebhook.Landing("sub-1", buyerTenant, buyer);
        stale.SignedAt = DateTimeOffset.UtcNow.AddMinutes(-6);
        var early = HubWebhook.Landing("sub-1", buyerTenant, buyer);
        early.SignedAt = DateTimeOffset.UtcNow.AddMinutes(6);
        var unsigned = HubWebhook.Landing("sub-1", buyerTenant, buyer);
        unsigned.SignatureHeader = "";

        foreach (var webhook in new[] { wrongKey, wrongSecret, stale, early, unsigned })
            Assert.Equal(HttpStatusCode.Unauthorized, await Deliver(webhook));

        Assert.Equal(0L, await Scalar("SELECT count(*) FROM marketplace_subscriptions"));
        Assert.Equal(1L, await Scalar("SELECT count(*) FROM tenants"));
    }

    [Fact]
    public async Task A_test_and_an_unknown_event_are_acknowledged_and_change_nothing()
    {
        Assert.Equal(HttpStatusCode.OK, await Deliver(new HubWebhook { Type = "webhook.test", Body = """{"test":true}""" }));
        Assert.Equal(HttpStatusCode.OK, await Deliver(HubWebhook.Event("subscription.invented", "sub-1")));

        Assert.Equal(0L, await Scalar("SELECT count(*) FROM marketplace_subscriptions"));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"marketplace":{"subscriptionId":"bad id with spaces"}}""")]
    // It becomes part of the address the platform calls to confirm.
    [InlineData("""{"marketplace":{"subscriptionId":"."}}""")]
    [InlineData("""{"marketplace":{"subscriptionId":".."}}""")]
    public async Task A_signed_body_that_names_no_subscription_is_refused(string body)
    {
        Assert.Equal(HttpStatusCode.BadRequest, await Deliver(new HubWebhook { Type = "landing.submitted", Body = body }));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM marketplace_subscriptions"));
    }

    [Fact]
    public async Task A_purchase_creates_the_organization_and_its_first_administrator_once()
    {
        var landing = HubWebhook.Landing("sub-1", buyerTenant, buyer, "Contoso S.p.A.");

        Assert.Equal(HttpStatusCode.OK, await Deliver(landing));
        Assert.Equal(HttpStatusCode.OK, await Deliver(landing));
        // A later submission of the same purchase changes no administrator.
        Assert.Equal(HttpStatusCode.OK, await Deliver(HubWebhook.Landing("sub-1", Guid.NewGuid(), Guid.NewGuid(), "Other")));

        Assert.Equal("Contoso S.p.A.:pending:business:t", await Scalar("""
            SELECT t.name||':'||m.state||':'||m.plan_id||':'||(m.confirm_due IS NOT NULL)::text::char
            FROM marketplace_subscriptions m JOIN tenants t ON t.id=m.tenant_id
            """));
        Assert.Equal($"Jane.Doe:!entra:false:{buyerTenant}:{buyer}", await Scalar("""
            SELECT string_agg(username||':'||password_hash||':'||must_change_password||':'||entra_tenant_id||':'||entra_object_id, ',')
            FROM administrators WHERE NOT is_bootstrap
            """));
        Assert.Equal(2L, await Scalar("SELECT count(*) FROM tenants"));
    }

    [Fact]
    public async Task Concurrent_deliveries_of_one_purchase_create_one_organization()
    {
        var deliveries = Enumerable.Range(0, 8)
            .Select(_ => Deliver(HubWebhook.Landing("sub-1", buyerTenant, buyer))).ToArray();

        Assert.All(await Task.WhenAll(deliveries), status => Assert.Equal(HttpStatusCode.OK, status));
        Assert.Equal(2L, await Scalar("SELECT count(*) FROM tenants"));
    }

    [Fact]
    public async Task A_second_purchase_of_the_same_Entra_tenant_is_another_organization()
    {
        await Deliver(HubWebhook.Landing("sub-1", buyerTenant, buyer));
        await Deliver(HubWebhook.Landing("sub-2", buyerTenant, buyer));

        Assert.Equal(3L, await Scalar("SELECT count(*) FROM tenants"));
        Assert.Equal(2L, await Scalar($"SELECT count(*) FROM administrators WHERE entra_object_id='{buyer}'"));
    }

    [Fact]
    public async Task Without_the_buyer_no_organization_is_created_and_the_reason_is_kept()
    {
        Assert.Equal(HttpStatusCode.OK, await Deliver(HubWebhook.Landing("sub-1", null, null)));

        Assert.Equal("missing_activated_by:t:t", await Scalar("""
            SELECT problem||':'||(tenant_id IS NULL)::text::char||':'||(confirm_due IS NULL)::text::char
            FROM marketplace_subscriptions
            """));
        Assert.Equal(1L, await Scalar("SELECT count(*) FROM tenants"));
    }

    [Fact]
    public async Task The_activation_that_carries_the_buyer_completes_a_missing_purchase()
    {
        await Deliver(HubWebhook.Landing("sub-1", buyerTenant, buyer, type: "subscription.activated"));

        Assert.Equal("active:t:t", await Scalar("""
            SELECT state||':'||(tenant_id IS NOT NULL)::text::char||':'||(confirm_due IS NULL)::text::char
            FROM marketplace_subscriptions
            """));
    }

    [Fact]
    public async Task Events_that_arrive_late_or_twice_do_not_undo_a_newer_state()
    {
        var start = DateTimeOffset.UtcNow.AddMinutes(-10);
        await Deliver(HubWebhook.Landing("sub-1", buyerTenant, buyer, at: start));
        var suspended = HubWebhook.Event("subscription.suspended", "sub-1", start.AddMinutes(3));
        Assert.Equal(HttpStatusCode.OK, await Deliver(suspended));
        // Older than the suspension, delivered after it.
        await Deliver(HubWebhook.Event("subscription.activated", "sub-1", start.AddMinutes(1)));
        await Deliver(HubWebhook.Event("subscription.reinstated", "sub-1", start.AddMinutes(2)));
        Assert.Equal("suspended", await Scalar("SELECT state FROM marketplace_subscriptions"));

        await Deliver(HubWebhook.Event("subscription.reinstated", "sub-1", start.AddMinutes(4)));
        Assert.Equal("active", await Scalar("SELECT state FROM marketplace_subscriptions"));
        // The same suspension again is a duplicate.
        await Deliver(suspended);
        Assert.Equal("active", await Scalar("SELECT state FROM marketplace_subscriptions"));

        await Deliver(HubWebhook.Event("subscription.unsubscribed", "sub-1", start));
        await Deliver(HubWebhook.Event("subscription.reinstated", "sub-1", start.AddMinutes(9)));
        Assert.Equal("unsubscribed", await Scalar("SELECT state FROM marketplace_subscriptions"));
    }

    [Fact]
    public async Task A_repeated_delivery_does_nothing_at_all()
    {
        await Deliver(HubWebhook.Landing("sub-1", buyerTenant, buyer));
        var suspended = HubWebhook.Event("subscription.suspended", "sub-1");
        await Deliver(suspended);
        await Execute("UPDATE marketplace_subscriptions SET status_due=clock_timestamp()+interval '1 hour'");
        var before = await Scalar("SELECT revision||' '||status_due FROM marketplace_subscriptions");

        // A retry, the same event with another key and another event with the same key.
        Assert.Equal(HttpStatusCode.OK, await Deliver(suspended));
        var (id, key) = (suspended.EventId, suspended.IdempotencyKey);
        suspended.IdempotencyKey = "another";
        Assert.Equal(HttpStatusCode.OK, await Deliver(suspended));
        suspended.IdempotencyKey = key;
        suspended.EventId = Guid.NewGuid().ToString();
        Assert.Equal(HttpStatusCode.OK, await Deliver(suspended));

        Assert.NotEqual(id, suspended.EventId);
        Assert.Equal(before, await Scalar("SELECT revision||' '||status_due FROM marketplace_subscriptions"));
    }

    [Fact]
    public async Task A_suspension_before_the_purchase_is_kept_and_nothing_is_confirmed()
    {
        await Deliver(HubWebhook.Event("subscription.suspended", "sub-1"));
        await Deliver(HubWebhook.Landing("sub-1", buyerTenant, buyer));

        Assert.Equal("suspended:t:t", await Scalar("""
            SELECT state||':'||(tenant_id IS NOT NULL)::text::char||':'||(confirm_due IS NULL)::text::char
            FROM marketplace_subscriptions
            """));
    }

    [Fact]
    public async Task A_plan_change_is_recorded_and_asks_for_the_status_at_once()
    {
        await Deliver(HubWebhook.Landing("sub-1", buyerTenant, buyer));
        await Execute("UPDATE marketplace_subscriptions SET status_due=clock_timestamp()+interval '1 hour'");

        await Deliver(HubWebhook.Event("subscription.plan_changed", "sub-1", plan: "enterprise"));

        Assert.Equal("enterprise:pending:t", await Scalar("""
            SELECT plan_id||':'||state||':'||(status_due<=clock_timestamp())::text::char FROM marketplace_subscriptions
            """));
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
