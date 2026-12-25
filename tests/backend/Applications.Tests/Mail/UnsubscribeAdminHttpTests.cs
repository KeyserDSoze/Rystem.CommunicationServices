using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Who unsubscribed, for the organization, and where hosted links point, for the platform
/// (002-FR-044, FR-047).</summary>
public sealed class UnsubscribeAdminHttpTests : TransportFixture
{
    private const string Setting = Delivery + "/unsubscribe", List = "/api/admin/email/unsubscribes/list",
        Remove = "/api/admin/email/unsubscribes/remove";

    [Fact]
    public async Task Only_the_platform_administrator_sets_where_hosted_links_point()
    {
        await using var host = Host();
        using var anonymous = new TestBrowser(host, "203.0.113.9");
        using var platform = await PlatformAsync(host);
        var (_, tenant) = await TenantAsync(host, platform, "Tenant one");
        using var _ = tenant;
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.SendAsync(HttpMethod.Get, Setting)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await tenant.SendAsync(HttpMethod.Get, Setting)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, await tenant.PostAsync(Setting, new { publicBaseUrl = "https://mail.example.test" }));
        using var raw = Client(host);
        Assert.Equal(HttpStatusCode.OK, (await Login(raw, Replacement)).StatusCode);
        using var forged = await raw.PostAsync(Setting, new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Contains("csrf_invalid", await forged.Content.ReadAsStringAsync());

        Assert.Equal(JsonValueKind.Null, (await ReadAsync(platform, Setting)).GetProperty("publicBaseUrl").ValueKind);
        var (status, saved) = await SendAsync(platform, Setting, new { publicBaseUrl = "https://Mail.Example.test/" });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("https://mail.example.test", saved.GetProperty("publicBaseUrl").GetString());
        Assert.Equal("invalid_request", await CodeAsync(platform, Setting,
            new { publicBaseUrl = "https://mail.example.test/portal" }, HttpStatusCode.BadRequest));
        Assert.Equal("https://mail.example.test", (await ReadAsync(platform, Setting)).GetProperty("publicBaseUrl").GetString());
        (status, saved) = await SendAsync(platform, Setting, new { publicBaseUrl = (string?)null });
        Assert.Equal((HttpStatusCode.OK, JsonValueKind.Null), (status, saved.GetProperty("publicBaseUrl").ValueKind));
        Assert.Equal(2L, await ScalarAsync("SELECT count(*) FROM email_transport_audit WHERE action='unsubscribe.settings_saved'"));
    }

    [Fact]
    public async Task The_organization_sees_and_removes_only_its_own_unsubscribes()
    {
        await using var host = Host();
        using var anonymous = new TestBrowser(host, "203.0.113.9");
        using var platform = await PlatformAsync(host);
        var (tenantId, tenant) = await TenantAsync(host, platform, "Tenant one");
        var (otherId, other) = await TenantAsync(host, platform, "Tenant two");
        using var _ = tenant;
        using var __ = other;
        await ExecuteAsync($"""
            INSERT INTO email_unsubscribes(tenant_id,sender_address,address) VALUES
                ('{tenantId}','news@one.test','bo@example.org'),('{tenantId}','news@one.test','ada@example.org'),
                ('{tenantId}','offers@one.test','ada@example.org'),('{otherId}','news@two.test','ada@example.org')
            """);
        static string[] Entries(JsonElement page) => page.GetProperty("entries").EnumerateArray()
            .Select(x => x.GetProperty("senderAddress").GetString() + " " + x.GetProperty("address").GetString()).ToArray();

        Assert.Equal(HttpStatusCode.Unauthorized, await anonymous.PostAsync(List, new { }));
        using var raw = Client(host);
        Assert.Equal(HttpStatusCode.OK, (await Login(raw, Replacement)).StatusCode);
        foreach (var path in new[] { List, Remove })
        {
            using var forged = await raw.PostAsync(path, new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Contains("csrf_invalid", await forged.Content.ReadAsStringAsync());
        }

        var (status, first) = await SendAsync(tenant, List, new { limit = 2 });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["news@one.test ada@example.org", "news@one.test bo@example.org"], Entries(first));
        var after = first.GetProperty("nextAfter");
        var (_, second) = await SendAsync(tenant, List, new { limit = 2, after });
        Assert.Equal(["offers@one.test ada@example.org"], Entries(second));
        Assert.Equal(JsonValueKind.Null, second.GetProperty("nextAfter").ValueKind);
        foreach (var invalid in new object[] { new { limit = 0 }, new { limit = 101 },
            new { after = new { senderAddress = "news@one.test" } } })
            Assert.Equal(HttpStatusCode.BadRequest, await tenant.PostAsync(List, invalid));

        var entry = new { senderAddress = "News@one.test", address = "ADA@example.org" };
        Assert.Equal(HttpStatusCode.NoContent, await tenant.PostAsync(Remove, entry));
        Assert.Equal("not_found", await CodeAsync(tenant, Remove, entry, HttpStatusCode.NotFound));
        Assert.Equal("not_found", await CodeAsync(tenant, Remove,
            new { senderAddress = "news@two.test", address = "ada@example.org" }, HttpStatusCode.NotFound));
        Assert.Equal(HttpStatusCode.BadRequest, await tenant.PostAsync(Remove, new { senderAddress = "news@one.test" }));
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM email_unsubscribes WHERE tenant_id='{otherId}'"));
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM email_transport_audit WHERE action='unsubscribe.removed' AND tenant_id='{tenantId}'"));
    }
}
