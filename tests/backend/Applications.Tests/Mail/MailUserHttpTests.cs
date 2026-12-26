using System.Net;
using System.Text.Json;
using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Domains.Mail.Authentication;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>The mail settings page of a mail user signed in with a one-time code an administrator hands over
/// (009-FR-003, US-009-01): their own app passwords and nothing else.</summary>
public sealed class MailUserHttpTests : UserPageFixture
{
    private Task<long> Count(string table, string where = "true") => lab.ScalarAsync<long>($"SELECT count(*) FROM {table} WHERE {where}");

    private async Task<bool> WorksAsync(string password, MailScopes scope = MailScopes.Imap, string address = Address)
    {
        await using var store = new PostgresMailCredentialStore(await lab.RoleAsync("rystem_mail_auth"));
        return (await new MailAuthenticationService(store).AuthenticateAsync(address, password, scope,
            IPAddress.Parse("198.51.100.99"), default)).Status == MailAuthStatus.Success;
    }

    [Fact]
    public async Task A_one_time_code_of_the_administrator_signs_the_user_in_once()
    {
        await using var _ = await StartAsync();
        var (status, created) = await SendAsync(admin, $"{Admin}/users/{anna}/invitations", new { });
        Assert.Equal(HttpStatusCode.Created, status);
        var code = created.GetProperty("code").GetString()!;
        Assert.Matches("^rymi_[a-z2-7]{32}$", code);
        Assert.InRange((created.GetProperty("expiresAt").GetDateTimeOffset() - DateTimeOffset.UtcNow).TotalHours, 71.9, 72.1);
        // The user is told, and the notice does not carry the code.
        var notice = Assert.Single(await InboxAsync()).TextBody!;
        Assert.Contains("one-time code", notice);
        Assert.DoesNotContain(code, notice);
        Assert.Equal(0, await Count("mail_user_invitations", $"digest = convert_to('{code}', 'UTF8')"));

        using var browser = new UserBrowser(host);
        Assert.Null(await browser.SessionAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await browser.PostAsync("invitation", new { address = "Anna@MAIL.test", code })).Status);

        var cookie = Assert.Single(browser.SetCookies, x => x.StartsWith(UserBrowser.Session + "=", StringComparison.Ordinal));
        foreach (var attribute in new[] { "secure", "httponly", "samesite=strict", "path=/" })
            Assert.Contains(attribute, cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("expires=", cookie, StringComparison.OrdinalIgnoreCase);
        var session = (await browser.SessionAsync())!.Value;
        Assert.Equal((Address, "anna", "invitation"), (session.GetProperty("address").GetString(),
            session.GetProperty("displayName").GetString(), session.GetProperty("method").GetString()));
        var imap = session.GetProperty("connection").GetProperty("imap");
        var smtp = session.GetProperty("connection").GetProperty("submission");
        Assert.Equal(("imap.platform.test", 993), (imap.GetProperty("host").GetString(), imap.GetProperty("port").GetInt32()));
        Assert.Equal(("smtp.platform.test", 465, 587), (smtp.GetProperty("host").GetString(), smtp.GetProperty("port").GetInt32(),
            smtp.GetProperty("startTlsPort").GetInt32()));

        using var second = new UserBrowser(host);
        var (again, refusal) = await second.PostAsync("invitation", new { address = Address, code });
        Assert.Equal((HttpStatusCode.Unauthorized, "sign_in_failed"), (again, refusal.GetProperty("code").GetString()));
        Assert.Empty(second.Cookies);
    }

    [Theory]
    [InlineData("wrong-code")]
    [InlineData("unknown-address")]
    [InlineData("other-user")]
    [InlineData("UPDATE mail_user_invitations SET expires_at = clock_timestamp() - interval '1 second'")]
    [InlineData("UPDATE mail_principals SET enabled = false")]
    [InlineData("UPDATE mail_mailboxes SET enabled = false")]
    [InlineData("UPDATE email_domains SET enabled = false, verified_until = NULL")]
    [InlineData("UPDATE tenants SET active = false")]
    [InlineData("newer-code")]
    public async Task A_code_that_may_not_be_used_is_refused_like_any_other(string fault)
    {
        await using var _ = await StartAsync();
        var bob = await lab.PrincipalAsync(tenant, "bob");
        await lab.MailboxAsync(tenant, domain, "bob@mail.test", bob);
        var code = await InviteAsync();
        var address = Address;
        if (fault == "wrong-code") code = UserInvitation.Create().Code;
        else if (fault == "unknown-address") address = "nobody@mail.test";
        else if (fault == "other-user") address = "bob@mail.test";
        else if (fault == "newer-code") await InviteAsync();
        else await lab.ExecuteAsync(fault);

        using var browser = new UserBrowser(host);
        var (status, body) = await browser.PostAsync("invitation", new { address, code });

        Assert.Equal((HttpStatusCode.Unauthorized, "sign_in_failed"), (status, body.GetProperty("code").GetString()));
        Assert.Empty(browser.Cookies);
        Assert.Equal(0, await Count("mail_user_sessions"));
    }

    [Theory]
    [InlineData(Address)]
    [InlineData("nobody@mail.test")]
    public async Task Guessing_codes_is_throttled_alike_for_known_and_unknown_addresses(string address)
    {
        await using var _ = await StartAsync();
        var code = await InviteAsync();
        using var browser = new UserBrowser(host);
        for (var i = 0; i < 10; i++)
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await browser.PostAsync("invitation", new { address, code = UserInvitation.Create().Code })).Status);

        var (status, body) = await browser.PostAsync("invitation", new { address, code });

        Assert.Equal((HttpStatusCode.TooManyRequests, "throttled"), (status, body.GetProperty("code").GetString()));
        // Guessing on the page does not lock the user's mail programs out.
        var (_, password) = await lab.AppPasswordAsync(tenant, anna);
        Assert.True(await WorksAsync(password));
    }

    [Fact]
    public async Task The_page_counts_attempts_by_the_address_its_own_edge_names()
    {
        // The administration behind its edge, the page behind another one.
        await using var _ = await StartAsync(new()
        {
            ["Administration:TrustedProxyAddress"] = "10.0.0.5", ["MailUser:TrustedProxyAddress"] = "10.0.0.6"
        });
        var code = await InviteAsync();
        using var guesser = new UserBrowser(host, "10.0.0.6") { Forwarded = "198.51.100.1" };
        for (var i = 0; i < 10; i++)
            await guesser.PostAsync("invitation", new { address = Address, code = UserInvitation.Create().Code });
        Assert.Equal(HttpStatusCode.TooManyRequests,
            (await guesser.PostAsync("invitation", new { address = Address, code })).Status);

        using var other = new UserBrowser(host, "10.0.0.6") { Forwarded = "198.51.100.2" };

        Assert.Equal(HttpStatusCode.NoContent, (await other.PostAsync("invitation", new { address = Address, code })).Status);
    }

    [Fact]
    public async Task A_user_creates_sees_and_revokes_their_own_app_passwords()
    {
        await using var _ = await StartAsync();
        using var browser = await InvitedAsync();

        var (status, created) = await browser.PostAsync("app-passwords", new { name = "Phone", scopes = new[] { "imap" }, expiresInDays = 30 });

        Assert.Equal(HttpStatusCode.Created, status);
        var password = created.GetProperty("password").GetString()!;
        Assert.StartsWith("rym_", password);
        Assert.True(await WorksAsync(password));
        Assert.False(await WorksAsync(password, MailScopes.Smtp));
        var notice = (await InboxAsync())[^1].TextBody!;
        Assert.Contains("\"Phone\"", notice);
        Assert.Contains("invitation code", notice);
        Assert.DoesNotContain(password, notice);
        var listed = Assert.Single((await browser.ReadAsync("app-passwords")).GetProperty("appPasswords").EnumerateArray());
        Assert.Equal(("Phone", "imap"), (listed.GetProperty("name").GetString(), listed.GetProperty("scopes")[0].GetString()));
        Assert.False(listed.TryGetProperty("password", out var none));
        Assert.Equal(1, await Count("mail_audit",
            $"action = 'app_password.issued' AND actor_principal_id = '{anna}' AND actor_administrator_id IS NULL"));
        // The administrator sees it too and can revoke it.
        Assert.Single((await ReadAsync(admin, $"{Admin}/users/{anna}/app-passwords")).GetProperty("appPasswords").EnumerateArray());

        var id = created.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await browser.PostAsync($"app-passwords/{id}/revoke", new { })).Status);
        Assert.False(await WorksAsync(password));
        Assert.Equal(1, await Count("mail_audit", $"action = 'app_password.revoked' AND actor_principal_id = '{anna}'"));
        Assert.Equal(HttpStatusCode.NotFound, (await browser.PostAsync($"app-passwords/{id}/revoke", new { })).Status);
    }

    [Theory]
    [InlineData("""{"name":"","scopes":["imap"]}""")]
    [InlineData("""{"name":"a","scopes":[]}""")]
    [InlineData("""{"name":"a","scopes":["pop3"]}""")]
    [InlineData("""{"name":"a","scopes":["imap"],"expiresInDays":0}""")]
    [InlineData("""{"name":"a","scopes":["imap"],"principalId":"00000000-0000-0000-0000-000000000001"}""")]
    public async Task An_invalid_request_issues_nothing(string json)
    {
        await using var _ = await StartAsync();
        using var browser = await InvitedAsync();

        var (status, _) = await browser.PostAsync("app-passwords", JsonSerializer.Deserialize<JsonElement>(json));

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(0, await Count("mail_app_passwords"));
    }

    [Fact]
    public async Task A_user_has_at_most_twenty_active_app_passwords()
    {
        await using var _ = await StartAsync();
        using var browser = await InvitedAsync();
        for (var i = 0; i < 20; i++) await lab.AppPasswordAsync(tenant, anna);

        var written = await lab.ScalarAsync<long>("SELECT count(*) FROM mail_content");
        var (status, body) = await browser.PostAsync("app-passwords", new { name = "One more", scopes = new[] { "imap" } });

        Assert.Equal((HttpStatusCode.Conflict, "limit_reached"), (status, body.GetProperty("code").GetString()));
        Assert.Equal(written, await lab.ScalarAsync<long>("SELECT count(*) FROM mail_content"));
    }

    [Fact]
    public async Task Creating_and_revoking_over_and_over_is_stopped_before_anything_is_written()
    {
        await using var _ = await StartAsync();
        using var browser = await InvitedAsync();
        var request = new { name = "Phone", scopes = new[] { "imap" } };
        for (var i = 0; i < 20; i++)
        {
            var (made, body) = await browser.PostAsync("app-passwords", request);
            Assert.Equal(HttpStatusCode.Created, made);
            Assert.Equal(HttpStatusCode.NoContent,
                (await browser.PostAsync($"app-passwords/{body.GetProperty("id").GetGuid()}/revoke", new { })).Status);
        }
        var messages = (await InboxAsync()).Count;
        var written = await lab.ScalarAsync<long>("SELECT count(*) FROM mail_content");

        var (status, refused) = await browser.PostAsync("app-passwords", request);

        Assert.Equal((HttpStatusCode.Conflict, "limit_reached"), (status, refused.GetProperty("code").GetString()));
        Assert.Equal((messages, written), ((await InboxAsync()).Count, await lab.ScalarAsync<long>("SELECT count(*) FROM mail_content")));
    }

    [Fact]
    public async Task Attempts_from_other_places_do_not_keep_a_user_out()
    {
        await using var _ = await StartAsync();
        var provider = await ProviderAsync();
        var code = await InviteAsync();
        // Each place stays within its own limit; together they name the account more often than one place may.
        for (var place = 0; place < 11; place++)
        {
            using var stranger = new UserBrowser(host, "203.0.113." + (100 + place));
            for (var i = 0; i < 10; i++) await BeginAsync(stranger, provider);
        }

        using var owner = new UserBrowser(host, "198.51.100.77");
        await BeginAsync(owner, provider);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsync("invitation", new { address = Address, code })).Status);
    }

    [Fact]
    public async Task A_user_reaches_no_app_password_of_anyone_else()
    {
        await using var _ = await StartAsync();
        var bob = await lab.PrincipalAsync(tenant, "bob");
        await lab.MailboxAsync(tenant, domain, "bob@mail.test", bob);
        var (other, password) = await lab.AppPasswordAsync(tenant, bob);
        using var browser = await InvitedAsync();

        Assert.Empty((await browser.ReadAsync("app-passwords")).GetProperty("appPasswords").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await browser.PostAsync($"app-passwords/{other}/revoke", new { })).Status);

        Assert.True(await WorksAsync(password, address: "bob@mail.test"));
    }

    [Theory]
    [InlineData("no-token")]
    [InlineData("other-token")]
    [InlineData("other-origin")]
    [InlineData("no-origin")]
    [InlineData("cross-site")]
    public async Task A_change_needs_the_token_and_the_origin_of_the_page(string fault)
    {
        await using var _ = await StartAsync();
        var bob = await lab.PrincipalAsync(tenant, "bob");
        await lab.MailboxAsync(tenant, domain, "bob@mail.test", bob);
        using var browser = await InvitedAsync();
        using var other = await InvitedAsync(bob, "bob@mail.test");
        var (existing, password) = await lab.AppPasswordAsync(tenant, anna);
        var origin = fault switch { "other-origin" => "https://evil.example", "no-origin" => null, _ => UserBrowser.Origin };
        if (fault == "no-token") browser.Csrf = null;
        if (fault == "other-token") browser.Csrf = other.Csrf;

        foreach (var path in new[] { "app-passwords", $"app-passwords/{existing}/revoke", "sign-out" })
        {
            using var response = await browser.SendAsync(HttpMethod.Post, "/api/user/" + path,
                new { name = "Phone", scopes = new[] { "imap" } }, origin, fetchSite: fault == "cross-site" ? "cross-site" : null);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }

        Assert.Equal(1, await Count("mail_app_passwords"));
        Assert.True(await WorksAsync(password));
        Assert.NotNull(await browser.SessionAsync());
    }

    [Theory]
    [InlineData("sign-out")]
    [InlineData("UPDATE mail_user_sessions SET seen_at = seen_at - interval '16 minutes'")]
    [InlineData("UPDATE mail_user_sessions SET expires_at = clock_timestamp() - interval '1 second'")]
    [InlineData("UPDATE mail_principals SET enabled = false")]
    [InlineData("UPDATE mail_mailboxes SET enabled = false")]
    [InlineData("UPDATE email_domains SET enabled = false, verified_until = NULL")]
    [InlineData("UPDATE tenants SET active = false")]
    [InlineData("newer-code")]
    public async Task A_session_ends_by_itself_or_when_the_account_may_no_longer_be_used(string end)
    {
        await using var _ = await StartAsync();
        using var browser = await InvitedAsync();
        Assert.InRange(await lab.ScalarAsync<double>(
            "SELECT extract(epoch FROM expires_at - created_at)::double precision FROM mail_user_sessions"), 3599, 3601);
        var stolen = browser.Cookies[UserBrowser.Session];
        if (end == "sign-out") Assert.Equal(HttpStatusCode.NoContent, (await browser.PostAsync("sign-out", new { })).Status);
        else if (end == "newer-code") await InviteAsync();
        else await lab.ExecuteAsync(end);
        browser.Cookies[UserBrowser.Session] = stolen;

        Assert.Null(await browser.SessionAsync());
        var (status, _) = await browser.PostAsync("app-passwords", new { name = "Phone", scopes = new[] { "imap" } });
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Equal(0, await Count("mail_app_passwords"));
        using var listed = await browser.SendAsync(HttpMethod.Get, "/api/user/app-passwords");
        Assert.Equal(HttpStatusCode.Unauthorized, listed.StatusCode);
    }

    [Fact]
    public async Task A_password_is_issued_only_together_with_its_notice()
    {
        var folder = Directory.CreateTempSubdirectory("broken").FullName;
        await using var _ = await StartAsync();
        using var browser = await InvitedAsync();
        // The content store stops working after the sign-in.
        Directory.Delete(lab.Folder, true);
        await File.WriteAllTextAsync(lab.Folder, "not a folder");
        try
        {
            var (status, body) = await browser.PostAsync("app-passwords", new { name = "Phone", scopes = new[] { "imap" } });

            Assert.Equal((HttpStatusCode.Conflict, "mail_notice_unavailable"), (status, body.GetProperty("code").GetString()));
            Assert.Equal(0, await Count("mail_app_passwords"));
        }
        finally
        {
            File.Delete(lab.Folder);
            Directory.CreateDirectory(lab.Folder);
            Directory.Delete(folder);
        }
    }

    [Fact]
    public async Task Refusals_and_sign_in_options_say_nothing_about_who_exists()
    {
        await using var _ = await StartAsync();
        await ProviderAsync();
        using var browser = new UserBrowser(host);

        var known = await browser.PostAsync("sign-in/options", new { address = Address });
        var unknown = await browser.PostAsync("sign-in/options", new { address = "nobody@mail.test" });
        var elsewhere = await browser.PostAsync("sign-in/options", new { address = "anna@elsewhere.test" });

        Assert.Equal((HttpStatusCode.OK, known.Body.GetRawText()), (unknown.Status, unknown.Body.GetRawText()));
        Assert.Equal("Contoso ID", known.Body.GetProperty("providers")[0].GetProperty("name").GetString());
        Assert.Empty(elsewhere.Body.GetProperty("providers").EnumerateArray());
    }

    [Fact]
    public async Task The_page_answers_only_https_and_never_the_administration_token()
    {
        await using var _ = await StartAsync();
        var client = host.CreateClient(new() { BaseAddress = new Uri("http://localhost"), AllowAutoRedirect = false });
        using var plain = await client.GetAsync("/api/user/session");
        Assert.Equal(HttpStatusCode.BadRequest, plain.StatusCode);
        // An administrator's session opens no user page, and a user's session no administration.
        using var response = await admin.SendAsync(HttpMethod.Get, "/api/user/app-passwords");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        using var user = await InvitedAsync();
        foreach (var path in new[] { Admin + "/users", "/api/admin/auth/me", "/api/admin/organizations/current" })
        {
            using var refused = await user.SendAsync(HttpMethod.Get, path);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        }
    }

    [Fact]
    public async Task The_page_is_off_unless_enabled_and_needs_its_own_role()
    {
        await using var _ = await StartAsync(new() { ["MailUser:Enabled"] = "false", ["MailUser:PublicUrl"] = null });
        using var browser = new UserBrowser(host);
        using var response = await browser.SendAsync(HttpMethod.Get, "/api/user/session");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var (status, _) = await SendAsync(admin, $"{Admin}/users/{anna}/invitations", new { });
        Assert.Equal(HttpStatusCode.Conflict, status);

        var overprivileged = Host(new()
        {
            ["MailUser:Enabled"] = "true", ["MailUser:PublicUrl"] = UserBrowser.Origin,
            ["ConnectionStrings:PostgresMailUser"] = ScopedConnection
        });
        Assert.Throws<InvalidOperationException>(() => overprivileged.CreateClient());
    }
}
