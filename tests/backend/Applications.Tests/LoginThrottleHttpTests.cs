using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class LoginThrottleHttpTests : PostgresHostFixture
{
    private const string Device = TestBrowser.Device;
    private const string Wrong = "wrong-password-000000";

    [Fact]
    public async Task Known_browser_signs_in_while_strangers_exhaust_the_account()
    {
        await using var host = Host();
        using var known = new TestBrowser(host, "198.51.100.10");
        Assert.Equal(HttpStatusCode.OK, await known.SignInAsync(Initial));

        await ExhaustAccountAsync(host, "admin");
        using var stranger = new TestBrowser(host, "203.0.113.200");
        Assert.Equal(HttpStatusCode.TooManyRequests, await stranger.SignInAsync(Initial));
        // Strangers behind the same address as the known browser do not block it either.
        using var neighbour = new TestBrowser(host, "198.51.100.10");
        Assert.Equal(HttpStatusCode.TooManyRequests, await neighbour.SignInAsync(Initial));

        Assert.Equal(HttpStatusCode.OK, await known.SignInAsync(Initial));
    }

    [Fact]
    public async Task Unknown_browsers_are_limited_per_client_before_the_account_limit()
    {
        await using var host = Host();
        using var first = new TestBrowser(host, "203.0.113.1");
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, await first.SignInAsync(Wrong));
        using (var refused = await first.PostSignInAsync(Initial))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(60), refused.Headers.RetryAfter?.Delta);
        }
        // Refused attempts of one client do not consume the budget of the account.
        for (var i = 0; i < 9; i++)
            Assert.Equal(HttpStatusCode.TooManyRequests, await first.SignInAsync(Wrong));

        for (var client = 2; client <= 4; client++)
        {
            using var other = new TestBrowser(host, "203.0.113." + client);
            for (var i = 0; i < 5; i++)
                Assert.Equal(HttpStatusCode.Unauthorized, await other.SignInAsync(Wrong));
        }
        using var fifth = new TestBrowser(host, "203.0.113.5");
        Assert.Equal(HttpStatusCode.TooManyRequests, await fifth.SignInAsync(Initial));
    }

    [Fact]
    public async Task Unknown_names_use_no_account_budget_and_answer_like_accounts()
    {
        await using var host = Host();
        using var client = new TestBrowser(host, "203.0.113.1");
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, await client.SignInAsync(Wrong, "nobody"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await client.SignInAsync(Wrong, "nobody"));
        // Another name from the same client answers the same whether it exists or not.
        Assert.Equal(HttpStatusCode.Unauthorized, await client.SignInAsync(Wrong, "somebody"));
        Assert.Equal(HttpStatusCode.OK, await client.SignInAsync(Initial));

        // A name that matches no account reaches the same account-wide limit as one that does.
        await ExhaustAccountAsync(host, "ghost");
        using var fifth = new TestBrowser(host, "203.0.113.200");
        Assert.Equal(HttpStatusCode.TooManyRequests, await fifth.SignInAsync(Wrong, "ghost"));
        using var sixth = new TestBrowser(host, "203.0.113.201");
        Assert.Equal(HttpStatusCode.OK, await sixth.SignInAsync(Initial));
    }

    [Fact]
    public async Task One_client_is_limited_across_names()
    {
        await using var host = Host();
        using var client = new TestBrowser(host, "203.0.113.1");
        for (var i = 0; i < 20; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, await client.SignInAsync(Wrong, "name" + i));
        Assert.Equal(HttpStatusCode.TooManyRequests, await client.SignInAsync(Initial));
        using var other = new TestBrowser(host, "203.0.113.2");
        Assert.Equal(HttpStatusCode.OK, await other.SignInAsync(Initial));
    }

    [Fact]
    public async Task Only_the_trusted_admin_proxy_supplies_the_client_address()
    {
        await using var host = Host(("Administration:TrustedProxyAddress", "10.0.0.2"));
        using var first = new TestBrowser(host, "10.0.0.2", "203.0.113.1");
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, await first.SignInAsync(Wrong));
        Assert.Equal(HttpStatusCode.TooManyRequests, await first.SignInAsync(Initial));
        using var second = new TestBrowser(host, "10.0.0.2", "203.0.113.2");
        Assert.Equal(HttpStatusCode.OK, await second.SignInAsync(Initial));

        // A caller that is not the proxy stays in one bucket, whatever it claims.
        for (var i = 0; i < 5; i++)
        {
            using var spoofing = new TestBrowser(host, "192.0.2.5", "198.51.100." + (i + 1));
            Assert.Equal(HttpStatusCode.Unauthorized, await spoofing.SignInAsync(Wrong));
        }
        using var again = new TestBrowser(host, "192.0.2.5", "198.51.100.99");
        Assert.Equal(HttpStatusCode.TooManyRequests, await again.SignInAsync(Initial));

        foreach (var forwarded in new string?[] { null, "not-an-address", "203.0.113.7, 203.0.113.8" })
        {
            using var broken = new TestBrowser(host, "10.0.0.2", forwarded);
            Assert.Equal(HttpStatusCode.BadRequest, await broken.SignInAsync(Initial));
        }
    }

    [Theory]
    [InlineData("10.0.0.0/24")]
    [InlineData("0.0.0.0")]
    [InlineData("proxy.internal")]
    public async Task Invalid_trusted_proxy_stops_startup(string address)
    {
        await using var host = Host(("Administration:TrustedProxyAddress", address));
        Assert.ThrowsAny<InvalidOperationException>(() => host.CreateClient());
    }

    [Fact]
    public async Task Known_browser_cookie_is_protected_digest_only_and_rotated()
    {
        await using var host = Host();
        using var browser = new TestBrowser(host, "198.51.100.10");
        Assert.Equal(HttpStatusCode.Unauthorized, await browser.SignInAsync(Wrong));
        Assert.Null(browser.Cookie(Device));
        using var response = await browser.PostSignInAsync(Initial);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var header = Assert.Single(response.Headers.GetValues("Set-Cookie"), x => x.StartsWith(Device + "=", StringComparison.Ordinal))
            .ToLowerInvariant();
        foreach (var attribute in new[] { "; secure", "; httponly", "; samesite=strict", "; path=/", "; max-age=7776000" })
            Assert.Contains(attribute, header);
        Assert.DoesNotContain("domain=", header);

        var first = browser.Cookie(Device)!;
        Assert.Matches("^[0-9A-F]{64}$", first);
        Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM admin_devices"));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Convert.FromHexString(first))),
            await ScalarAsync("SELECT upper(encode(token_digest,'hex')) FROM admin_devices"));
        Assert.Equal(HttpStatusCode.OK, await browser.SignInAsync(Initial));
        Assert.NotEqual(first, browser.Cookie(Device));
        Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM admin_devices"));
    }

    [Fact]
    public async Task A_copied_cookie_has_one_budget_and_an_expired_or_foreign_one_has_none()
    {
        await using var host = Host();
        using var known = new TestBrowser(host, "198.51.100.10");
        Assert.Equal(HttpStatusCode.OK, await known.SignInAsync(Initial));
        using var copy = new TestBrowser(host, "203.0.113.50");
        copy.SetCookie(Device, known.Cookie(Device)!);
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, await copy.SignInAsync(Wrong));
        Assert.Equal(HttpStatusCode.TooManyRequests, await copy.SignInAsync(Wrong));

        // The same cookie is worth nothing for another account, expired or unknown.
        await ExhaustAccountAsync(host, "admin");
        await ExecuteAsync("DELETE FROM admin_attempt_windows WHERE bucket LIKE 'device:%'");
        foreach (var value in new[] { new string('A', 64), "malformed" })
        {
            using var forged = new TestBrowser(host, "203.0.113.60");
            forged.SetCookie(Device, value);
            Assert.Equal(HttpStatusCode.TooManyRequests, await forged.SignInAsync(Initial));
        }
        await ExecuteAsync("UPDATE admin_devices SET expires_at=clock_timestamp()-interval '1 second'");
        Assert.Equal(HttpStatusCode.TooManyRequests, await known.SignInAsync(Initial));
    }

    [Fact]
    public async Task At_most_ten_browsers_are_remembered_and_the_state_is_shared_between_hosts()
    {
        await using var host = Host();
        using var oldest = new TestBrowser(host, "198.51.100.1");
        Assert.Equal(HttpStatusCode.OK, await oldest.SignInAsync(Initial));
        using var newest = new TestBrowser(host, "198.51.100.2");
        for (var i = 0; i < 10; i++)
        {
            await ExecuteAsync("DELETE FROM admin_attempt_windows");
            using var browser = new TestBrowser(host, "198.51.100." + (20 + i));
            Assert.Equal(HttpStatusCode.OK, await (i == 9 ? newest : browser).SignInAsync(Initial));
        }
        Assert.Equal(10L, await ScalarAsync("SELECT count(*) FROM admin_devices"));

        await ExecuteAsync("DELETE FROM admin_attempt_windows");
        await ExhaustAccountAsync(host, "admin");
        await using var restarted = Host();
        using var forgotten = oldest.MoveTo(restarted);
        Assert.Equal(HttpStatusCode.TooManyRequests, await forgotten.SignInAsync(Initial));
        using var remembered = newest.MoveTo(restarted);
        Assert.Equal(HttpStatusCode.OK, await remembered.SignInAsync(Initial));
    }

    [Fact]
    public async Task A_shared_browser_stays_known_for_each_account_until_that_account_is_disabled()
    {
        await using var host = Host();
        using var browser = new TestBrowser(host, "198.51.100.10");
        Assert.Equal(HttpStatusCode.OK, await browser.SignInAsync(Initial));
        Assert.Equal(HttpStatusCode.NoContent, await browser.PostAsync("/api/admin/auth/password",
            new { oldPassword = Initial, newPassword = Replacement }));
        Assert.Equal(HttpStatusCode.OK, await browser.SignInAsync(Replacement));
        const string memberPassword = "member-temporary-password-1";
        using var created = await browser.SendAsync(HttpMethod.Post, "/api/admin/organizations/current/administrators",
            new { username = "second", initialPassword = memberPassword });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var member = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var tenant = (Guid)(await ScalarAsync("SELECT tenant_id FROM administrators WHERE is_bootstrap"))!;

        using var shared = new TestBrowser(host, "198.51.100.20");
        Assert.Equal(HttpStatusCode.OK, await shared.SignInAsync(Replacement));
        Assert.Equal(HttpStatusCode.OK, await shared.SignInAsync(memberPassword, "second", tenant));
        await ExecuteAsync("DELETE FROM admin_attempt_windows");
        await ExhaustAccountAsync(host, "admin");
        Assert.Equal(HttpStatusCode.OK, await shared.SignInAsync(Replacement));

        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM admin_devices WHERE administrator_id='{member}'"));
        await ExecuteAsync("DELETE FROM admin_attempt_windows");
        Assert.Equal(HttpStatusCode.OK, await browser.SignInAsync(Replacement));
        Assert.Equal(HttpStatusCode.NoContent, await browser.PostAsync(
            $"/api/admin/organizations/current/administrators/{member}/enabled", new { enabled = false }));
        Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM admin_devices WHERE administrator_id='{member}'"));
    }

    [Fact]
    public async Task Changing_the_password_forgets_every_other_browser()
    {
        await using var host = Host();
        using var other = new TestBrowser(host, "198.51.100.30");
        Assert.Equal(HttpStatusCode.OK, await other.SignInAsync(Initial));
        using var current = new TestBrowser(host, "198.51.100.10");
        Assert.Equal(HttpStatusCode.OK, await current.SignInAsync(Initial));
        Assert.Equal(HttpStatusCode.NoContent, await current.PostAsync("/api/admin/auth/password",
            new { oldPassword = Initial, newPassword = Replacement }));
        Assert.Equal(1L, await ScalarAsync("SELECT count(*) FROM admin_devices"));

        await ExhaustAccountAsync(host, "admin");
        Assert.Equal(HttpStatusCode.TooManyRequests, await other.SignInAsync(Replacement));
        Assert.Equal(HttpStatusCode.OK, await current.SignInAsync(Replacement));
    }

    // Strangers guess until the account-wide limit refuses them; earlier sign-ins of the window count too.
    private async Task ExhaustAccountAsync(WebApplicationFactory<Program> host, string username)
    {
        var last = HttpStatusCode.OK;
        for (var client = 1; client <= 5; client++)
        {
            using var attacker = new TestBrowser(host, "203.0.113." + (100 + client));
            for (var i = 0; i < 5; i++)
            {
                last = await attacker.SignInAsync(Wrong, username);
                Assert.Contains(last, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests });
            }
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, last);
    }

    private WebApplicationFactory<Program> Host(params (string Key, string Value)[] settings) =>
        MakeFactory(Initial).WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(settings.ToDictionary(x => x.Key, x => (string?)x.Value)));
            builder.ConfigureServices(services => services.AddSingleton<IStartupFilter, PeerFilter>());
        });

    private async Task ExecuteAsync(string sql)
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        return await command.ExecuteScalarAsync();
    }
}
