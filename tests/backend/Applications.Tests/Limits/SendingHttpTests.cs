using System.Net;
using System.Text.Json;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Limits;

/// <summary>The customer's view and the operator's management of limits and pauses (015-AC-08, AC-12, AC-14, AC-15,
/// AC-17, AC-18).</summary>
public sealed class SendingHttpTests : TransportFixture
{
    private const string Mine = "/api/admin/email/sending";
    private const string Platform = "/api/admin/platform/sending";

    private static object Settings(long version, int startingPerHour = 100, int startingPerDay = 500,
        int standardPerHour = 2000, int standardPerDay = 10000, int perMessage = 20, bool autoPause = true,
        int windowHours = 24, int minimumSample = 100, int minimumHard = 20, int hardPercent = 10,
        int complaintWindowHours = 168, int minimumComplaints = 5, int complaintPerMille = 3) => new
    {
        startingPerHour, startingPerDay, standardPerHour, standardPerDay, perMessage, autoPause, windowHours,
        minimumSample, minimumHard, hardPercent, complaintWindowHours, minimumComplaints, complaintPerMille, version
    };

    private static JsonElement Organization(JsonElement overview, Guid id) => overview.GetProperty("organizations")
        .EnumerateArray().Single(x => x.GetProperty("organizationId").GetGuid() == id);

    private static (int, int, int) Limits(JsonElement view)
    {
        var limits = view.GetProperty("limits");
        return (limits.GetProperty("perHour").GetInt32(), limits.GetProperty("perDay").GetInt32(),
            limits.GetProperty("perMessage").GetInt32());
    }

    [Fact]
    public async Task A_customer_sees_its_level_limits_use_and_failures()
    {
        await using var host = Host();
        using var platform = await PlatformAsync(host);
        var (id, customer) = await TenantAsync(host, platform, "Acme");
        using var _ = customer;
        await ExecuteAsync($"""
            INSERT INTO email_sending_usage(tenant_id,minute,recipients) VALUES
                ('{id}',date_trunc('minute',clock_timestamp()-interval '5 hours'),7),
                ('{id}',date_trunc('minute',clock_timestamp()-interval '5 minutes'),3);
            INSERT INTO email_sending_outcomes(tenant_id,hour,sample,hard,complaints)
                VALUES ('{id}',date_bin('1 hour',clock_timestamp(),'2000-01-01Z'),12,2,1),
                    ('{id}',date_bin('1 hour',clock_timestamp()-interval '100 hours','2000-01-01Z'),30,0,2)
            """);

        var view = await ReadAsync(customer, Mine);

        Assert.Equal("starting", view.GetProperty("level").GetString());
        Assert.Equal((100, 500, 20), Limits(view));
        Assert.Equal((3, 10), (view.GetProperty("used").GetProperty("lastHour").GetInt32(),
            view.GetProperty("used").GetProperty("lastDay").GetInt32()));
        var failures = view.GetProperty("failures");
        Assert.Equal((12, 2, 24, 100, 20, 10), (failures.GetProperty("answered").GetInt32(),
            failures.GetProperty("permanent").GetInt32(), failures.GetProperty("windowHours").GetInt32(),
            failures.GetProperty("minimumAnswered").GetInt32(), failures.GetProperty("minimumFailures").GetInt32(),
            failures.GetProperty("percent").GetInt32()));
        // Complaints are looked at over a longer window.
        var complaints = view.GetProperty("complaints");
        Assert.Equal((42, 3, 168, 5, 3), (complaints.GetProperty("answered").GetInt32(),
            complaints.GetProperty("complaints").GetInt32(), complaints.GetProperty("windowHours").GetInt32(),
            complaints.GetProperty("minimumComplaints").GetInt32(), complaints.GetProperty("perMille").GetInt32()));
        var row = Organization(await ReadAsync(platform, Platform), id).GetProperty("complaints");
        Assert.Equal((42, 3), (row.GetProperty("answered").GetInt32(), row.GetProperty("complaints").GetInt32()));
        Assert.Equal(JsonValueKind.Null, view.GetProperty("paused").ValueKind);
        using var anonymous = new TestBrowser(host, "198.51.100.30");
        using var refused = await anonymous.SendAsync(HttpMethod.Get, Mine);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }

    [Fact]
    public async Task Only_the_operator_reads_and_changes_the_limits_of_others()
    {
        await using var host = Host();
        using var platform = await PlatformAsync(host);
        var (id, customer) = await TenantAsync(host, platform, "Acme");
        using var _ = customer;

        using var read = await customer.SendAsync(HttpMethod.Get, Platform);
        Assert.Equal(HttpStatusCode.Forbidden, read.StatusCode);
        foreach (var (path, body) in new (string, object)[]
        {
            (Platform + "/settings", Settings(0)),
            ($"{Platform}/organizations/{id}/limits", new { level = "standard", version = 0 }),
            ($"{Platform}/organizations/{id}/pause", new { reason = "No", version = 0 }),
            ($"{Platform}/organizations/{id}/release", new { reason = "No", version = 0 })
        })
        {
            using var response = await customer.SendAsync(HttpMethod.Post, path, body);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            using var forged = await platform.SendAsync(HttpMethod.Post, path, body, forged: true);
            Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        }
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM email_sending_events"));
    }

    [Fact]
    public async Task The_operator_sets_the_defaults_within_their_ranges_and_every_change_is_recorded()
    {
        await using var host = Host();
        using var platform = await PlatformAsync(host);
        var overview = await ReadAsync(platform, Platform);
        var settings = overview.GetProperty("settings");
        Assert.Equal((100, 500, 2000, 10000, 20, 100, 20, 10), (settings.GetProperty("startingPerHour").GetInt32(),
            settings.GetProperty("startingPerDay").GetInt32(), settings.GetProperty("standardPerHour").GetInt32(),
            settings.GetProperty("standardPerDay").GetInt32(), settings.GetProperty("perMessage").GetInt32(),
            settings.GetProperty("minimumSample").GetInt32(), settings.GetProperty("minimumHard").GetInt32(),
            settings.GetProperty("hardPercent").GetInt32()));
        Assert.Equal((168, 5, 3), (settings.GetProperty("complaintWindowHours").GetInt32(),
            settings.GetProperty("minimumComplaints").GetInt32(), settings.GetProperty("complaintPerMille").GetInt32()));

        foreach (var invalid in new[]
        {
            Settings(0, startingPerHour: 0), Settings(0, startingPerHour: 600, startingPerDay: 500),
            Settings(0, standardPerDay: 10_000_001), Settings(0, perMessage: 21), Settings(0, windowHours: 169),
            Settings(0, minimumSample: 19), Settings(0, minimumHard: 4), Settings(0, minimumSample: 30, minimumHard: 31),
            Settings(0, hardPercent: 1), Settings(0, hardPercent: 101), Settings(0, complaintWindowHours: 0),
            Settings(0, complaintWindowHours: 169), Settings(0, minimumComplaints: 1),
            Settings(0, minimumComplaints: 1_000_001), Settings(0, complaintPerMille: 0),
            Settings(0, complaintPerMille: 101)
        })
            Assert.Equal("invalid_request", await CodeAsync(platform, Platform + "/settings", invalid, HttpStatusCode.BadRequest));
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(platform, Platform + "/settings",
            Settings(0, startingPerHour: 40, complaintPerMille: 2))).Status);
        Assert.Equal("version_conflict", await CodeAsync(platform, Platform + "/settings", Settings(0), HttpStatusCode.Conflict));

        settings = (await ReadAsync(platform, Platform)).GetProperty("settings");
        Assert.Equal((40, 2, 1L), (settings.GetProperty("startingPerHour").GetInt32(),
            settings.GetProperty("complaintPerMille").GetInt32(), settings.GetProperty("version").GetInt64()));
        Assert.Equal(1L, await ScalarAsync(
            "SELECT count(*) FROM email_sending_events WHERE action='settings' AND actor_id IS NOT NULL AND tenant_id IS NULL"));
    }

    [Fact]
    public async Task The_operator_raises_a_customer_by_level_or_by_its_own_figures()
    {
        await using var host = Host();
        using var platform = await PlatformAsync(host);
        var (id, customer) = await TenantAsync(host, platform, "Acme");
        using var _ = customer;
        var path = $"{Platform}/organizations/{id}/limits";

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(platform, path, new { level = "standard", version = 0 })).Status);
        Assert.Equal((2000, 10000, 20), Limits(await ReadAsync(customer, Mine)));
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(platform, path,
            new { level = "standard", perHour = 5000, perDay = 40000, version = 1 })).Status);
        Assert.Equal((5000, 40000, 20), Limits(await ReadAsync(customer, Mine)));
        var row = Organization(await ReadAsync(platform, Platform), id);
        Assert.Equal(("Acme", "standard", 5000, 40000, 2L), (row.GetProperty("organizationName").GetString(),
            row.GetProperty("level").GetString(), row.GetProperty("perHour").GetInt32(), row.GetProperty("perDay").GetInt32(),
            row.GetProperty("version").GetInt64()));

        foreach (var invalid in new object[]
        {
            new { level = "other", version = 2 }, new { level = "standard", perHour = 0, version = 2 },
            new { level = "standard", perHour = 100, perDay = 50, version = 2 },
            new { level = "standard", perDay = 10_000_001, version = 2 }
        })
            Assert.Equal("invalid_request", await CodeAsync(platform, path, invalid, HttpStatusCode.BadRequest));
        Assert.Equal("version_conflict", await CodeAsync(platform, path, new { level = "starting", version = 1 },
            HttpStatusCode.Conflict));
        using var unknown = await platform.SendAsync(HttpMethod.Post, $"{Platform}/organizations/{Guid.NewGuid()}/limits",
            new { level = "standard", version = 0 });
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(2L, await ScalarAsync($"SELECT count(*) FROM email_sending_events WHERE action='limits' AND tenant_id='{id}'"));
    }

    [Fact]
    public async Task The_operator_pauses_and_releases_with_a_reason_and_both_are_in_the_history()
    {
        await using var host = Host();
        using var platform = await PlatformAsync(host);
        var (id, customer) = await TenantAsync(host, platform, "Acme");
        using var _ = customer;
        var pause = $"{Platform}/organizations/{id}/pause";
        var release = $"{Platform}/organizations/{id}/release";

        foreach (var reason in new[] { null, "", "   ", new string('x', 501), "a\u0000b" })
            Assert.Equal("invalid_request", await CodeAsync(platform, pause, new { reason, version = 0 }, HttpStatusCode.BadRequest));
        Assert.Equal("conflict", await CodeAsync(platform, release, new { reason = "Early", version = 0 }, HttpStatusCode.Conflict));
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(platform, pause, new { reason = "Reported for spam", version = 0 })).Status);

        var paused = (await ReadAsync(customer, Mine)).GetProperty("paused");
        Assert.Equal((false, "Reported for spam"), (paused.GetProperty("automatic").GetBoolean(),
            paused.GetProperty("reason").GetString()));
        Assert.Equal("conflict", await CodeAsync(platform, pause, new { reason = "Again", version = 1 }, HttpStatusCode.Conflict));
        Assert.Equal("version_conflict", await CodeAsync(platform, release, new { reason = "Fine", version = 0 },
            HttpStatusCode.Conflict));
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(platform, release, new { reason = "Agreed with them", version = 1 })).Status);

        var view = await ReadAsync(customer, Mine);
        Assert.Equal(JsonValueKind.Null, view.GetProperty("paused").ValueKind);
        var history = view.GetProperty("history").EnumerateArray().ToArray();
        Assert.Equal(["released", "paused"], history.Select(x => x.GetProperty("action").GetString()!));
        // Why it was released is the operator's note; why it was paused is for the customer.
        Assert.Equal((JsonValueKind.Null, "Reported for spam"), (history[0].GetProperty("reason").ValueKind,
            history[1].GetProperty("reason").GetString()));
        var operatorHistory = (await ReadAsync(platform, Platform)).GetProperty("history").EnumerateArray().First();
        Assert.Equal(("released", "Agreed with them", id), (operatorHistory.GetProperty("action").GetString(),
            operatorHistory.GetProperty("reason").GetString(), operatorHistory.GetProperty("organizationId").GetGuid()));
    }

    [Fact]
    public async Task Paused_organizations_are_listed_first()
    {
        await using var host = Host();
        using var platform = await PlatformAsync(host);
        var (first, a) = await TenantAsync(host, platform, "Acme");
        var (second, b) = await TenantAsync(host, platform, "Zulu");
        using var _ = a;
        using var __ = b;
        await ExecuteAsync($"""
            UPDATE email_sending_controls SET paused_at=clock_timestamp(), pause_automatic=true, pause_sample=200,
                pause_hard=40 WHERE tenant_id='{second}'
            """);

        var rows = (await ReadAsync(platform, Platform)).GetProperty("organizations").EnumerateArray().ToArray();

        Assert.Equal([second, first], rows.Take(2).Select(x => x.GetProperty("organizationId").GetGuid()));
        var paused = rows[0].GetProperty("paused");
        Assert.Equal((true, 200, 40), (paused.GetProperty("automatic").GetBoolean(), paused.GetProperty("answered").GetInt32(),
            paused.GetProperty("failures").GetInt32()));
    }
}
