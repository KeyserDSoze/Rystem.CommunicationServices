using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Marketplace;

/// <summary>What the portal shows of a subscription and its usage, and to whom (013-AC-15).</summary>
public sealed class MarketplaceViewHttpTests : PostgresHostFixture, IAsyncLifetime
{
    private const string Mine = "/api/admin/marketplace/subscription", All = "/api/admin/marketplace/subscriptions";
    private readonly Guid buyerTenant = Guid.NewGuid(), buyer = Guid.NewGuid();
    private WebApplicationFactory<Program> host = null!;
    private HttpClient admin = null!;
    private Guid own, other;

    public new async Task InitializeAsync()
    {
        await base.InitializeAsync();
        host = MarketplaceHost.Create(factory, ScopedConnection);
        admin = Client(host);
        await Login(admin, Initial);
        using (var changed = await Post(admin, "password",
                   new { oldPassword = Initial, newPassword = Replacement }, await Csrf(admin)))
            Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
        await Login(admin, Replacement);
        own = (Guid)(await Scalar("SELECT tenant_id FROM administrators WHERE is_bootstrap"))!;
        using var webhooks = Client(host);
        foreach (var subscription in new[] { "sub-other", "sub-lost" })
        {
            using var request = HubWebhook.Landing(subscription, buyerTenant,
                subscription == "sub-lost" ? null : buyer, "Fabrikam").Request();
            using var response = await webhooks.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        other = (Guid)(await Scalar("SELECT tenant_id FROM marketplace_subscriptions WHERE subscription_id='sub-other'"))!;
    }

    public new async Task DisposeAsync()
    {
        admin?.Dispose();
        if (host is not null) await host.DisposeAsync();
        await base.DisposeAsync();
    }

    [Fact]
    public async Task An_organization_sees_its_plan_its_allowance_and_what_was_reported()
    {
        using (var none = await admin.GetAsync(Mine)) Assert.Equal(HttpStatusCode.NotFound, none.StatusCode);
        Assert.False((await Me(admin)).GetProperty("marketplace").GetProperty("subscription").GetBoolean());

        await Execute($"""
            INSERT INTO marketplace_subscriptions(subscription_id,tenant_id,state,plan_id,offer_id,is_test,term_start,term_end,
                    status_checked_at,allowances,usage_days,usage_billed,usage_read_at,fee)
                VALUES ('sub-own','{own}','active','business','mail-offer',true,'2026-12-15Z','2027-12-15Z',clock_timestamp(),
                    '[{Allowance("email_sent", 1000, 1015)},{Allowance("other", 1, 1)}]','{Days}',true,clock_timestamp(),
                    '{Fee}');
            INSERT INTO marketplace_usage_batches(id,tenant_id,subscription_id,meter,tag_code,quantity,occurred_at,reported_at,
                    created_at,rated_pau,included_quantity,billable_quantity,remaining_quantity)
                VALUES ('{Guid.NewGuid()}','{own}','sub-own','email','email_sent',7,clock_timestamp(),clock_timestamp(),
                    clock_timestamp()-interval '1 minute',30.1235,2,5,0);
            INSERT INTO marketplace_usage_batches(id,tenant_id,subscription_id,meter,tag_code,quantity,occurred_at,error)
                VALUES ('{Guid.NewGuid()}','{own}','sub-own','email','email_sent',2,clock_timestamp(),'http_500');
            INSERT INTO marketplace_usage(tenant_id,message_id,meter,quantity,batch_id)
                SELECT '{own}', gen_random_uuid(), meter, quantity, id FROM marketplace_usage_batches WHERE tenant_id='{own}';
            INSERT INTO marketplace_usage(tenant_id,message_id,meter,quantity) VALUES ('{own}', gen_random_uuid(), 'email', 3);
            INSERT INTO marketplace_usage(tenant_id,message_id,meter,quantity) VALUES ('{other}', gen_random_uuid(), 'email', 500);
            """);

        Assert.True((await Me(admin)).GetProperty("marketplace").GetProperty("subscription").GetBoolean());
        using var response = await admin.GetAsync(Mine);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(text);
        var view = document.RootElement;
        Assert.Equal(("sub-own", "active", "business", true), (view.GetProperty("subscriptionId").GetString(),
            view.GetProperty("state").GetString(), view.GetProperty("planId").GetString(), view.GetProperty("isTest").GetBoolean()));
        // One row for each meter: the platform counts one thing today.
        var meter = Assert.Single(view.GetProperty("meters").EnumerateArray());
        Assert.Equal(("email", "email_sent"), (meter.GetProperty("meter").GetString(), meter.GetProperty("tagCode").GetString()));
        var allowance = meter.GetProperty("allowance");
        Assert.Equal((1000m, 1015m, 0m, 15m), (allowance.GetProperty("includedQuantity").GetDecimal(),
            allowance.GetProperty("usedQuantity").GetDecimal(), allowance.GetProperty("remainingQuantity").GetDecimal(),
            allowance.GetProperty("billableQuantity").GetDecimal()));
        Assert.Equal((7, 5), (meter.GetProperty("reportedUnits").GetInt32(), meter.GetProperty("pendingUnits").GetInt32()));
        var reports = view.GetProperty("reports").EnumerateArray().ToArray();
        Assert.Equal([2, 7], reports.Select(x => x.GetProperty("quantity").GetInt32()));
        // As the hub answered; nothing for what it has not rated.
        Assert.Equal(JsonValueKind.Null, reports[0].GetProperty("rating").ValueKind);
        Assert.Equal("30.1235", reports[1].GetProperty("rating").GetProperty("ratedPau").GetRawText());
        Assert.Equal(5m, reports[1].GetProperty("rating").GetProperty("billableQuantity").GetDecimal());
        Assert.True(view.GetProperty("billed").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, view.GetProperty("usageReadAt").ValueKind);
        var days = view.GetProperty("days").EnumerateArray().ToArray();
        Assert.Equal(["2026-12-25", "2026-12-24"], days.Select(x => x.GetProperty("date").GetString()));
        var tags = days[0].GetProperty("tags").EnumerateArray().ToArray();
        Assert.Equal(("email", "email_sent", "30.1235"), (tags[0].GetProperty("meter").GetString(),
            tags[0].GetProperty("tagCode").GetString(), tags[0].GetProperty("ratedPau").GetRawText()));
        Assert.Equal((JsonValueKind.Null, "later", JsonValueKind.Null), (tags[1].GetProperty("meter").ValueKind,
            tags[1].GetProperty("tagCode").GetString(), tags[1].GetProperty("ratedPau").ValueKind));
        Assert.Equal(("124", "accepted"), (days[0].GetProperty("usageEvent").GetProperty("quantity").GetRawText(),
            days[0].GetProperty("usageEvent").GetProperty("status").GetString()));
        Assert.Equal(JsonValueKind.Null, days[1].GetProperty("usageEvent").ValueKind);
        // The fee, as the hub gave it: what it left out stays unknown.
        Assert.Equal("93.5483871", days[0].GetProperty("usageEvent").GetProperty("feePau").GetRawText());
        var fee = view.GetProperty("fee");
        Assert.Equal(("daily_prorated", "2900", "93.5483871", JsonValueKind.Null), (fee.GetProperty("accrual").GetString(),
            fee.GetProperty("monthlyPau").GetRawText(), fee.GetProperty("accruedPau").GetRawText(),
            fee.GetProperty("periodEnd").ValueKind));
        Assert.DoesNotContain("sub-other", text);
        Assert.DoesNotContain("500,", text);
    }

    [Fact]
    public async Task Usage_is_counted_for_each_service_in_the_current_period_without_a_cost()
    {
        var (app, old, gone, sent, before) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await Execute($"""
            INSERT INTO organization_services(tenant_id,id,name,created_at) VALUES
                ('{own}','{app}','App',clock_timestamp()), ('{own}','{old}','Old',clock_timestamp()),
                ('{own}','{gone}','Gone',clock_timestamp());
            UPDATE organization_services SET archived_at=clock_timestamp() WHERE id IN ('{old}','{gone}');
            INSERT INTO marketplace_subscriptions(subscription_id,tenant_id,state,term_start,status_checked_at,allowances)
                VALUES ('sub-own','{own}','active',clock_timestamp()-interval '10 days',clock_timestamp(),'[]');
            INSERT INTO marketplace_usage_batches(id,tenant_id,subscription_id,meter,tag_code,quantity,occurred_at,reported_at) VALUES
                ('{sent}','{own}','sub-own','email','email_sent',13,clock_timestamp(),clock_timestamp()),
                ('{before}','{own}','sub-own','email','email_sent',108,clock_timestamp()-interval '40 days',
                    clock_timestamp()-interval '40 days');
            INSERT INTO marketplace_usage(tenant_id,message_id,meter,quantity,batch_id,service_id) VALUES
                ('{own}',gen_random_uuid(),'email',7,'{sent}',NULL), ('{own}',gen_random_uuid(),'email',3,NULL,NULL),
                ('{own}',gen_random_uuid(),'email',5,NULL,'{app}'), ('{own}',gen_random_uuid(),'email',2,'{sent}','{app}'),
                ('{own}',gen_random_uuid(),'email',100,'{before}','{app}'), ('{own}',gen_random_uuid(),'email',4,'{sent}','{old}'),
                ('{own}',gen_random_uuid(),'email',8,'{before}','{gone}');
            INSERT INTO marketplace_usage(tenant_id,message_id,meter,quantity) VALUES ('{other}',gen_random_uuid(),'email',500);
            """);
        var first = (string)(await Scalar($"SELECT name FROM organization_services WHERE tenant_id='{own}' AND is_default"))!;

        using var response = await admin.GetAsync(Mine);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var services = document.RootElement.GetProperty("services").EnumerateArray().Select(x =>
            (x.GetProperty("name").GetString(), x.GetProperty("meter").GetString(), x.GetProperty("units").GetInt64(),
                x.GetProperty("archived").GetBoolean())).ToArray();
        // An archived service is listed while it has something of the period to show.
        Assert.Equal([(first, "email", 10L, false), ("App", "email", 7L, false), ("Old", "email", 4L, true)], services);
        // What the services add up to is what the meter says.
        var meter = Assert.Single(document.RootElement.GetProperty("meters").EnumerateArray());
        Assert.Equal(21, meter.GetProperty("reportedUnits").GetInt64() + meter.GetProperty("pendingUnits").GetInt64());
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("fee").ValueKind);
    }

    [Fact]
    public async Task Without_included_emails_the_period_is_the_subscription_term()
    {
        // What the hub answers for a plan billed on consumption only: no allowance at all.
        await Execute($"""
            INSERT INTO marketplace_subscriptions(subscription_id,tenant_id,state,plan_id,term_start,status_checked_at,allowances)
                VALUES ('sub-own','{own}','active','payg',clock_timestamp()-interval '10 days',clock_timestamp(),'[]');
            INSERT INTO marketplace_usage_batches(id,tenant_id,subscription_id,meter,tag_code,quantity,occurred_at,reported_at) VALUES
                ('{Guid.NewGuid()}','{own}','sub-own','email','email_sent',4,clock_timestamp(),clock_timestamp()),
                ('{Guid.NewGuid()}','{own}','sub-own','email','email_sent',9,clock_timestamp()-interval '40 days',
                    clock_timestamp()-interval '40 days');
            """);

        using var response = await admin.GetAsync(Mine);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var meter = Assert.Single(document.RootElement.GetProperty("meters").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, meter.GetProperty("allowance").ValueKind);
        Assert.Equal(4, meter.GetProperty("reportedUnits").GetInt32());
        Assert.Empty(document.RootElement.GetProperty("days").EnumerateArray());
    }

    [Fact]
    public async Task The_platform_operator_sees_every_purchase_and_what_is_stuck()
    {
        await Execute($"""
            UPDATE marketplace_subscriptions SET confirm_error='activation_failed', usage_days='{Days}',
                allowances='[{Allowance("email_sent", 1000, 1015)}]' WHERE subscription_id='sub-other';
            INSERT INTO marketplace_usage_batches(id,tenant_id,subscription_id,meter,tag_code,quantity,occurred_at,error)
                VALUES ('{Guid.NewGuid()}','{other}','sub-other','email','email_sent',4,clock_timestamp(),'subscription_not_found');
            INSERT INTO marketplace_usage(tenant_id,message_id,meter,quantity,batch_id)
                SELECT '{other}', gen_random_uuid(), 'email', 4, id FROM marketplace_usage_batches;
            INSERT INTO marketplace_usage(tenant_id,message_id,meter,quantity) VALUES ('{other}', gen_random_uuid(), 'email', 1);
            """);

        using var response = await admin.GetAsync(All);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var listed = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray()
            .ToDictionary(x => x.GetProperty("subscriptionId").GetString()!);
        Assert.Equal(["sub-lost", "sub-other"], listed.Keys.Order());
        var stuck = listed["sub-other"];
        Assert.Equal(("Fabrikam", "pending", "activation_failed", "subscription_not_found"),
            (stuck.GetProperty("organizationName").GetString(), stuck.GetProperty("state").GetString(),
                stuck.GetProperty("confirmError").GetString(), stuck.GetProperty("reportError").GetString()));
        var pending = Assert.Single(stuck.GetProperty("pending").EnumerateArray());
        Assert.Equal(("email", 5), (pending.GetProperty("meter").GetString(), pending.GetProperty("units").GetInt32()));
        Assert.NotEqual(JsonValueKind.Null, pending.GetProperty("oldestAt").ValueKind);
        Assert.Equal(15m, stuck.GetProperty("allowances")[0].GetProperty("billableQuantity").GetDecimal());
        Assert.Equal(["2026-12-25", "2026-12-24"],
            stuck.GetProperty("days").EnumerateArray().Select(x => x.GetProperty("date").GetString()));
        Assert.Equal("30.1235", stuck.GetProperty("days")[0].GetProperty("tags")[0].GetProperty("ratedPau").GetRawText());
        var lost = listed["sub-lost"];
        Assert.Equal((JsonValueKind.Null, "missing_activated_by"),
            (lost.GetProperty("organizationId").ValueKind, lost.GetProperty("problem").GetString()));
    }

    [Fact]
    public async Task Another_organization_sees_neither_the_list_nor_a_subscription_that_is_not_its_own()
    {
        using var tenant = Client(host);
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/admin/organizations")
               {
                   Content = JsonContent.Create(new { name = "Plain", username = "plain", initialPassword = "tenant-initial-secret-123" })
               })
        {
            request.Headers.Add("X-CSRF-TOKEN", await Csrf(admin));
            using var created = await admin.SendAsync(request);
            var organization = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
            using (var first = await Post(tenant, "login", new { username = "plain", password = "tenant-initial-secret-123", tenantId = organization }, await Csrf(tenant)))
                Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            using (var changed = await Post(tenant, "password",
                       new { oldPassword = "tenant-initial-secret-123", newPassword = "tenant-replacement-password-123" }, await Csrf(tenant)))
                Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
            using var second = await Post(tenant, "login", new { username = "plain", password = "tenant-replacement-password-123", tenantId = organization }, await Csrf(tenant));
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        }

        using var list = await tenant.GetAsync(All);
        Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
        using var mine = await tenant.GetAsync(Mine);
        Assert.Equal(HttpStatusCode.NotFound, mine.StatusCode);
        using var anonymous = Client(host);
        using var refused = await anonymous.GetAsync(Mine);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }

    [Fact]
    public async Task Without_the_marketplace_there_is_nothing_to_see_and_sessions_do_not_mention_it()
    {
        using var plain = Client();
        using (var login = await Login(plain, Replacement)) Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        Assert.False((await Me(plain)).TryGetProperty("marketplace", out _));
        foreach (var path in new[] { Mine, All })
        {
            using var absent = await plain.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
        }
        using var offered = await plain.GetAsync("/api/admin/auth/entra");
        Assert.False((await offered.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("enabled").GetBoolean());
    }

    private const string Days = """
        [{"date":"2026-12-24","tags":[{"tagCode":"email_sent","quantity":10,"includedQuantity":10,"billableQuantity":0,"ratedPau":0}]},
         {"date":"2026-12-25","tags":[{"tagCode":"email_sent","quantity":1015,"includedQuantity":1000,"billableQuantity":15,
             "ratedPau":30.1235},{"tagCode":"later","quantity":2}],
           "usageEvent":{"dimension":"agic-pau","quantity":124,"feePau":93.5483871,"status":"accepted"}}]
        """;

    // A hub that says nothing about the end of the period.
    private const string Fee = """
        {"accrual":"daily_prorated","monthlyPau":2900,"accruedPau":93.5483871,"periodStart":"2026-12-15T00:00:00+00:00"}
        """;

    private static string Allowance(string tag, int included, int used) => JsonSerializer.Serialize(new
    {
        tagCode = tag, includedQuantity = included, usedQuantity = used, remainingQuantity = Math.Max(0, included - used),
        billableQuantity = Math.Max(0, used - included), periodStart = "2026-01-01T00:00:00+00:00",
        periodEnd = "2030-01-01T00:00:00+00:00"
    });

    private static async Task<JsonElement> Me(HttpClient client) =>
        await client.GetFromJsonAsync<JsonElement>("/api/admin/auth/me");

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
