using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rystem.CommunicationServices.Infrastructures.Marketplace;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Marketplace;

/// <summary>Customer administrators sign in with Microsoft Entra ID (013-AC-07, AC-08).</summary>
public sealed class EntraSignInHttpTests : PostgresHostFixture, IAsyncLifetime
{
    private const string Entra = "/api/admin/auth/entra";
    private const string Colleagues = "/api/admin/organizations/current/administrators/entra";
    private const string Members = "/api/admin/organizations/current/administrators";
    private readonly Guid buyerTenant = Guid.NewGuid(), buyer = Guid.NewGuid(), colleague = Guid.NewGuid();
    private readonly FakeEntra entra = new();
    private readonly TestClock clock = new();
    private WebApplicationFactory<Program> host = null!;
    private Guid organization;

    public new async Task InitializeAsync()
    {
        await base.InitializeAsync();
        host = MarketplaceHost.Create(MfaHost(clock), ScopedConnection, new()
        {
            ["Marketplace:Entra:AuthorizationEndpoint"] = FakeEntra.AuthorizeEndpoint,
            ["Marketplace:Entra:TokenEndpoint"] = FakeEntra.TokenEndpoint,
            ["Marketplace:Entra:Issuer"] = FakeEntra.IssuerTemplate
        }).WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton(new EntraBackchannel(entra))));
        using var webhooks = Client(host);
        await DeliverAsync(webhooks, HubWebhook.Landing("sub-1", buyerTenant, buyer));
        organization = (Guid)(await Scalar("SELECT tenant_id FROM marketplace_subscriptions"))!;
    }

    public new async Task DisposeAsync()
    {
        if (host is not null) await host.DisposeAsync();
        await base.DisposeAsync();
    }

    private TestBrowser Browser() => new(host, "203.0.113.7");

    [Fact]
    public async Task The_portal_offers_Microsoft_sign_in_only_with_the_marketplace()
    {
        using var browser = Browser();
        using var offered = await browser.SendAsync(HttpMethod.Get, Entra);
        Assert.True((await Json(offered)).GetProperty("enabled").GetBoolean());

        using var other = Client();
        using var absent = await other.GetAsync(Entra);
        Assert.False((await Json(absent)).GetProperty("enabled").GetBoolean());
        using var started = await other.PostAsync(Entra + "/start", null);
        Assert.Equal(HttpStatusCode.NotFound, started.StatusCode);
    }

    [Fact]
    public async Task Sign_in_starts_with_state_nonce_and_PKCE()
    {
        using var browser = Browser();

        using var started = await browser.SendAsync(HttpMethod.Post, Entra + "/start", new { });

        var url = new Uri((await Json(started)).GetProperty("url").GetString()!);
        Assert.StartsWith(FakeEntra.AuthorizeEndpoint + "?", url.AbsoluteUri);
        var query = FakeEntra.Query(url.Query);
        Assert.Equal(("code", MarketplaceHost.ClientId, "https://localhost/api/admin/auth/entra/callback", "S256"),
            (query["response_type"], query["client_id"], query["redirect_uri"], query["code_challenge_method"]));
        Assert.Contains("openid", query["scope"]);
        Assert.Equal(43, query["code_challenge"].Length);
        Assert.True(query["state"].Length >= 32 && query["nonce"].Length >= 32);
        var cookie = Assert.Single(started.Headers.GetValues("Set-Cookie"), x => x.StartsWith("__Host-rystem-entra=")).ToLowerInvariant();
        foreach (var attribute in new[] { "httponly", "secure", "samesite=lax", "path=/" }) Assert.Contains(attribute, cookie);
        Assert.DoesNotContain(query["state"], cookie);
    }

    [Fact]
    public async Task The_buyer_is_the_first_administrator_and_a_multi_factor_sign_in_is_enough()
    {
        using var browser = Browser();

        Assert.Equal("/?entra=signed-in", await SignInAsync(browser, buyerTenant, buyer, "pwd", "mfa"));

        var me = await MeAsync(browser);
        Assert.Equal((organization.ToString(), "Jane.Doe", "entra", false, true, false),
            (me.GetProperty("tenantId").GetString(), me.GetProperty("username").GetString(), me.GetProperty("provider").GetString(),
                me.GetProperty("mfaEnrollmentRequired").GetBoolean(), me.GetProperty("mfaVerified").GetBoolean(),
                me.GetProperty("isPlatformAdministrator").GetBoolean()));
        using var current = await browser.SendAsync(HttpMethod.Get, "/api/admin/organizations/current");
        Assert.Equal("Contoso", (await Json(current)).GetProperty("name").GetString());
        // A public client: PKCE proves the exchange, no secret is sent unless one is configured.
        var exchange = Assert.Single(entra.TokenRequests);
        Assert.False(exchange.ContainsKey("client_secret"));
        Assert.Equal("authorization_code", exchange["grant_type"]);
    }

    [Fact]
    public async Task Without_a_second_factor_at_Entra_the_platform_factor_is_enrolled_and_then_asked()
    {
        using var browser = Browser();
        Assert.Equal("/?entra=signed-in", await SignInAsync(browser, buyerTenant, buyer, "pwd"));
        Assert.True((await MeAsync(browser)).GetProperty("mfaEnrollmentRequired").GetBoolean());
        using (var refused = await browser.SendAsync(HttpMethod.Get, "/api/admin/organizations/current"))
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        var enrolment = await Enrolment.CreateAsync(browser, clock);

        Assert.Equal("/?entra=code", await SignInAsync(browser, buyerTenant, buyer, "pwd"));

        using (var me = await browser.SendAsync(HttpMethod.Get, "/api/admin/auth/me"))
            Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
        using (var pending = await browser.SendAsync(HttpMethod.Get, Entra + "/pending"))
            Assert.Equal("code", (await Json(pending)).GetProperty("step").GetString());
        using (var wrong = await browser.SendAsync(HttpMethod.Post, Entra + "/second-factor", new { code = "000000" }))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
            Assert.Equal("mfa_invalid", (await Json(wrong)).GetProperty("code").GetString());
        }
        Assert.Equal(HttpStatusCode.NoContent,
            await browser.PostAsync(Entra + "/second-factor", new { code = clock.Code(enrolment.Secret) }));
        Assert.True((await MeAsync(browser)).GetProperty("mfaVerified").GetBoolean());
        clock.NextStep();
        // The pending sign-in is spent.
        Assert.Equal(HttpStatusCode.Unauthorized,
            await browser.PostAsync(Entra + "/second-factor", new { code = clock.Code(enrolment.Secret) }));
    }

    [Theory]
    [InlineData("nonce", "another")]
    [InlineData("aud", "another-client")]
    [InlineData("azp", "another-client")]
    [InlineData("iss", "https://login.entra.test/11111111-1111-1111-1111-111111111111/v2.0")]
    [InlineData("iss", "https://elsewhere.test/v2.0")]
    [InlineData("tid", "not-a-guid")]
    [InlineData("tid", null)]
    [InlineData("oid", null)]
    [InlineData("oid", "jane@contoso.test")]
    [InlineData("expired", true)]
    [InlineData("signature", null)]
    public async Task A_token_that_is_not_exactly_right_signs_nobody_in(string claim, object? value)
    {
        if (claim == "signature") entra.SignWithAnotherKey = true;
        else entra.Changes[claim] = value;
        using var browser = Browser();

        Assert.Equal("/?entra=failed", await SignInAsync(browser, buyerTenant, buyer, "mfa"));

        Assert.Equal(0L, await Scalar("SELECT count(*) FROM admin_sessions"));
        using var pending = await browser.SendAsync(HttpMethod.Get, Entra + "/pending");
        Assert.Equal(HttpStatusCode.NotFound, pending.StatusCode);
    }

    [Fact]
    public async Task The_answer_counts_only_once_and_only_in_the_browser_that_started()
    {
        using var victim = Browser();
        using var attacker = Browser();
        var (code, state) = await StartAsync(attacker, buyerTenant, buyer, "mfa");
        var callback = $"{Entra}/callback?code={code}&state={state}";

        // Login CSRF: the attacker's answer opened in another browser.
        Assert.Equal("/?entra=failed", await FollowAsync(victim, callback));
        await StartAsync(victim, buyerTenant, buyer);
        Assert.Equal("/?entra=failed", await FollowAsync(victim, callback));
        Assert.Equal("/?entra=failed", await FollowAsync(attacker, $"{Entra}/callback?code={code}&state=another"));
        (code, state) = await StartAsync(attacker, buyerTenant, buyer, "mfa");
        callback = $"{Entra}/callback?code={code}&state={state}";
        Assert.Equal("/?entra=signed-in", await FollowAsync(attacker, callback));
        Assert.Equal("/?entra=failed", await FollowAsync(attacker, callback));

        (_, state) = await StartAsync(victim, buyerTenant, buyer);
        Assert.Equal("/?entra=failed", await FollowAsync(victim, $"{Entra}/callback?error=access_denied&state={state}"));
        Assert.Equal("/?entra=failed", await FollowAsync(victim, $"{Entra}/callback"));
    }

    [Fact]
    public async Task Nobody_else_is_let_in_whatever_their_address_says()
    {
        // The same address as the buyer, but another object ID; and the buyer's object ID in another tenant.
        foreach (var (tenant, user) in new[] { (buyerTenant, colleague), (Guid.NewGuid(), buyer) })
        {
            using var browser = Browser();

            Assert.Equal("/?entra=unknown", await SignInAsync(browser, tenant, user, "mfa"));

            using var pending = await browser.SendAsync(HttpMethod.Get, Entra + "/pending");
            var shown = await Json(pending);
            Assert.Equal(("unknown", tenant.ToString(), user.ToString()), (shown.GetProperty("step").GetString(),
                shown.GetProperty("entraTenantId").GetString(), shown.GetProperty("entraObjectId").GetString()));
            using var me = await browser.SendAsync(HttpMethod.Get, "/api/admin/auth/me");
            Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized,
                await browser.PostAsync(Entra + "/select", new { organizationId = organization }));
        }
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM admin_sessions"));
    }

    [Fact]
    public async Task A_buyer_of_two_subscriptions_chooses_the_organization()
    {
        using var webhooks = Client(host);
        await DeliverAsync(webhooks, HubWebhook.Landing("sub-2", buyerTenant, buyer, "Contoso Labs"));
        var second = (Guid)(await Scalar("SELECT tenant_id FROM marketplace_subscriptions WHERE subscription_id='sub-2'"))!;
        using var browser = Browser();

        Assert.Equal("/?entra=choose", await SignInAsync(browser, buyerTenant, buyer, "mfa"));

        using (var pending = await browser.SendAsync(HttpMethod.Get, Entra + "/pending"))
            Assert.Equal(["Contoso", "Contoso Labs"], (await Json(pending)).GetProperty("organizations").EnumerateArray()
                .Select(x => x.GetProperty("name").GetString()).Order());
        Assert.Equal(HttpStatusCode.Unauthorized,
            await browser.PostAsync(Entra + "/select", new { organizationId = Guid.NewGuid() }));
        Assert.Equal(HttpStatusCode.NoContent, await browser.PostAsync(Entra + "/select", new { organizationId = second }));
        Assert.Equal(second.ToString(), (await MeAsync(browser)).GetProperty("tenantId").GetString());
    }

    [Fact]
    public async Task A_sign_in_left_unfinished_can_be_cancelled()
    {
        using var webhooks = Client(host);
        await DeliverAsync(webhooks, HubWebhook.Landing("sub-2", buyerTenant, buyer, "Contoso Labs"));
        using var browser = Browser();
        Assert.Equal("/?entra=choose", await SignInAsync(browser, buyerTenant, buyer, "mfa"));

        Assert.Equal(HttpStatusCode.NoContent, await browser.PostAsync(Entra + "/cancel", new { }));

        using (var pending = await browser.SendAsync(HttpMethod.Get, Entra + "/pending"))
            Assert.Equal(HttpStatusCode.NotFound, pending.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            await browser.PostAsync(Entra + "/select", new { organizationId = organization }));
    }

    [Fact]
    public async Task What_is_left_to_do_expires_after_five_minutes_however_often_it_is_tried()
    {
        using var browser = Browser();
        await SignInAsync(browser, buyerTenant, buyer, "pwd");
        var enrolment = await Enrolment.CreateAsync(browser, clock);
        Assert.Equal("/?entra=code", await SignInAsync(browser, buyerTenant, buyer, "pwd"));

        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(HttpStatusCode.Unauthorized, await browser.PostAsync(Entra + "/second-factor", new { code = "" }));
        clock.Advance(TimeSpan.FromMinutes(2));

        Assert.Equal(HttpStatusCode.Unauthorized,
            await browser.PostAsync(Entra + "/second-factor", new { code = clock.Code(enrolment.Secret) }));
        using var after = await browser.SendAsync(HttpMethod.Get, Entra + "/pending");
        Assert.Equal(HttpStatusCode.NotFound, after.StatusCode);
    }

    [Fact]
    public async Task An_administrator_adds_a_colleague_of_the_same_tenant()
    {
        using var admin = Browser();
        await SignInAsync(admin, buyerTenant, buyer, "mfa");

        using (var created = await admin.SendAsync(HttpMethod.Post, Colleagues,
                   new { objectId = colleague, label = "sam.smith@contoso.test" }))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var member = await Json(created);
            Assert.Equal(("sam.smith", true, false), (member.GetProperty("username").GetString(),
                member.GetProperty("entra").GetBoolean(), member.GetProperty("mustChangePassword").GetBoolean()));
        }
        using (var again = await admin.SendAsync(HttpMethod.Post, Colleagues, new { objectId = colleague, label = "x" }))
        {
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
            Assert.Equal("already_exists", (await Json(again)).GetProperty("code").GetString());
        }
        foreach (var invalid in new object[] { new { label = "x" }, new { objectId = Guid.Empty }, new { objectId = "sam" },
                     new { objectId = Guid.NewGuid(), label = new string('a', 321) } })
            Assert.Equal(HttpStatusCode.BadRequest, await admin.PostAsync(Colleagues, invalid));
        // A label that is no username still gives one.
        Assert.Equal(HttpStatusCode.Created, await admin.PostAsync(Colleagues, new { objectId = Guid.NewGuid() }));
        Assert.Equal(HttpStatusCode.Created,
            await admin.PostAsync(Colleagues, new { objectId = Guid.NewGuid(), label = "sam.smith@other.test" }));

        using var theirs = Browser();
        Assert.Equal("/?entra=signed-in", await SignInAsync(theirs, buyerTenant, colleague, "mfa"));
        Assert.Equal(organization.ToString(), (await MeAsync(theirs)).GetProperty("tenantId").GetString());
        using var elsewhere = Browser();
        Assert.Equal("/?entra=unknown", await SignInAsync(elsewhere, Guid.NewGuid(), colleague, "mfa"));

        using var listed = await admin.SendAsync(HttpMethod.Get, Members);
        Assert.Equal(4, (await Json(listed)).EnumerateArray().Count(x => x.GetProperty("entra").GetBoolean()));
    }

    [Fact]
    public async Task An_organization_without_a_subscription_takes_no_Microsoft_account()
    {
        using var plain = MarketplaceHost.Create(factory, ScopedConnection);
        using var client = Client(plain);
        await Login(client, Initial);
        using (var changed = await Post(client, "password",
                   new { oldPassword = Initial, newPassword = Replacement }, await Csrf(client)))
            Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
        await Login(client, Replacement);
        using var request = new HttpRequestMessage(HttpMethod.Post, Colleagues) { Content = JsonContent.Create(new { objectId = colleague }) };
        request.Headers.Add("X-CSRF-TOKEN", await Csrf(client));

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM administrators WHERE is_bootstrap AND entra_object_id IS NOT NULL"));
    }

    [Fact]
    public async Task A_Microsoft_account_has_no_password_and_none_can_be_given_to_it()
    {
        using var admin = Browser();
        await SignInAsync(admin, buyerTenant, buyer, "mfa");
        using var created = await admin.SendAsync(HttpMethod.Post, Colleagues, new { objectId = colleague, label = "sam@contoso.test" });
        var target = (await Json(created)).GetProperty("id").GetGuid();
        const string temporary = "temporary-password-000001";

        using var anonymous = Browser();
        Assert.Equal(HttpStatusCode.Unauthorized, await anonymous.SignInAsync("!entra", "Jane.Doe", organization));
        Assert.Equal(HttpStatusCode.BadRequest,
            await admin.PostAsync("/api/admin/auth/password", new { oldPassword = "!entra", newPassword = Replacement }));
        // A reset by a colleague removes the platform factor of the account and sets no password.
        var enrolment = await Enrolment.CreateAsync(admin, clock);
        await SignInAsync(admin, buyerTenant, buyer, "mfa");
        using var theirs = Browser();
        await SignInAsync(theirs, buyerTenant, colleague, "pwd");
        await Enrolment.CreateAsync(theirs, clock);
        foreach (var body in new object[] { new { temporaryPassword = temporary, code = clock.Code(enrolment.Secret) },
                     new { code = clock.Code(enrolment.Secret, 1) } })
            Assert.Equal(HttpStatusCode.NoContent, await admin.PostAsync($"{Members}/{target}/reset", body));
        Assert.Equal("!entra:false:0", await Scalar($"""
            SELECT password_hash||':'||must_change_password::text||':'||(SELECT count(*) FROM admin_mfa
                WHERE administrator_id=a.id) FROM administrators a WHERE id='{target}'
            """));
        Assert.Equal(HttpStatusCode.Unauthorized, await anonymous.SignInAsync(temporary, "sam", organization));
        Assert.Equal("/?entra=signed-in", await SignInAsync(theirs, buyerTenant, colleague, "mfa"));
        // Without a password, a current code alone confirms changes of one's own factor.
        clock.NextStep();
        clock.NextStep();
        // The minute's attempts of the account are spent by now.
        await Scalar("DELETE FROM admin_attempt_windows");
        Assert.Equal(HttpStatusCode.OK,
            await admin.PostAsync("/api/admin/auth/mfa/recovery-codes", new { code = clock.Code(enrolment.Secret) }));
        Assert.Equal(HttpStatusCode.BadRequest, await admin.PostAsync("/api/admin/auth/mfa/recovery-codes", new { code = "000000" }));
    }

    [Fact]
    public async Task A_local_account_still_needs_a_temporary_password_to_be_reset()
    {
        using var admin = Browser();
        await SignInAsync(admin, buyerTenant, buyer, "mfa");
        var enrolment = await Enrolment.CreateAsync(admin, clock);
        await SignInAsync(admin, buyerTenant, buyer, "mfa");
        using var created = await admin.SendAsync(HttpMethod.Post, Members,
            new { username = "local", initialPassword = "temporary-password-000002" });
        var target = (await Json(created)).GetProperty("id").GetGuid();

        Assert.NotEqual(HttpStatusCode.NoContent,
            await admin.PostAsync($"{Members}/{target}/reset", new { code = clock.Code(enrolment.Secret) }));
        Assert.Equal(0L, await Scalar($"SELECT count(*) FROM administrators WHERE id='{target}' AND password_hash='!entra'"));
    }

    [Fact]
    public async Task A_disabled_account_cannot_sign_in_and_a_suspended_subscription_still_can()
    {
        using var admin = Browser();
        await SignInAsync(admin, buyerTenant, buyer, "mfa");
        using var created = await admin.SendAsync(HttpMethod.Post, Colleagues, new { objectId = colleague });
        var target = (await Json(created)).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, await admin.PostAsync($"{Members}/{target}/enabled", new { enabled = false }));
        using var theirs = Browser();
        Assert.Equal("/?entra=unknown", await SignInAsync(theirs, buyerTenant, colleague, "mfa"));

        using var webhooks = Client(host);
        await DeliverAsync(webhooks, HubWebhook.Event("subscription.suspended", "sub-1"));
        Assert.Equal("/?entra=signed-in", await SignInAsync(theirs, buyerTenant, buyer, "mfa"));
    }

    private async Task<(string Code, string State)> StartAsync(TestBrowser browser, Guid tenant, Guid user,
        params string[] methods)
    {
        using var started = await browser.SendAsync(HttpMethod.Post, Entra + "/start", new { });
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var url = new Uri((await Json(started)).GetProperty("url").GetString()!);
        return (entra.Consent(url, tenant, user, methods), Uri.EscapeDataString(FakeEntra.Query(url.Query)["state"]));
    }

    private static async Task<string> FollowAsync(TestBrowser browser, string callback)
    {
        using var back = await browser.SendAsync(HttpMethod.Get, callback);
        Assert.Equal(HttpStatusCode.Redirect, back.StatusCode);
        return back.Headers.Location!.OriginalString;
    }

    private async Task<string> SignInAsync(TestBrowser browser, Guid tenant, Guid user, params string[] methods)
    {
        var (code, state) = await StartAsync(browser, tenant, user, methods);
        return await FollowAsync(browser, $"{Entra}/callback?code={code}&state={state}");
    }

    private static async Task<JsonElement> MeAsync(TestBrowser browser)
    {
        using var response = await browser.SendAsync(HttpMethod.Get, "/api/admin/auth/me");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await Json(response);
    }

    private static Task<JsonElement> Json(HttpResponseMessage response) => response.Content.ReadFromJsonAsync<JsonElement>();

    private static async Task DeliverAsync(HttpClient client, HubWebhook webhook)
    {
        using var request = webhook.Request();
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<object?> Scalar(string sql)
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        return await command.ExecuteScalarAsync();
    }
}
