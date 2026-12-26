using System.Net.Http.Json;
using System.Net;
using System.Text.Json;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Sign-in to the mail settings page with the organization's identity provider (009-FR-004, FR-005,
/// AC-02).</summary>
public sealed class MailUserOidcHttpTests : UserPageFixture
{
    private Task<long> Count(string table, string where = "true") => lab.ScalarAsync<long>($"SELECT count(*) FROM {table} WHERE {where}");

    private static async Task<string?> UnlinkedAsync(UserBrowser browser)
    {
        using var response = await browser.SendAsync(HttpMethod.Get, "/api/user/oidc/unlinked");
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("subject").GetString();
    }

    private static Dictionary<string, object> Email(string value, bool verified = true) =>
        new() { ["email"] = value, ["email_verified"] = verified };

    [Fact]
    public async Task The_browser_is_sent_to_the_provider_with_state_nonce_and_pkce()
    {
        await using var _ = await StartAsync();
        var id = await ProviderAsync();
        using var browser = new UserBrowser(host);

        var url = await BeginAsync(browser, id);

        var target = new Uri(url);
        Assert.Equal(provider.Root + "/authorize", target.GetLeftPart(UriPartial.Path));
        var query = System.Web.HttpUtility.ParseQueryString(target.Query);
        Assert.Equal(("code", "web-client", "https://localhost/api/user/oidc/callback", "S256"),
            (query["response_type"], query["client_id"], query["redirect_uri"], query["code_challenge_method"]));
        Assert.Contains("openid", query["scope"]!.Split(' '));
        Assert.Equal(Address, query["login_hint"]);
        foreach (var name in new[] { "state", "nonce", "code_challenge" }) Assert.True(query[name]!.Length >= 32, name);
        var cookie = Assert.Single(browser.SetCookies);
        foreach (var attribute in new[] { UserBrowser.State + "=", "secure", "httponly", "samesite=lax", "path=/" })
            Assert.Contains(attribute, cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(query["state"], browser.Cookies[UserBrowser.State]);
    }

    [Fact]
    public async Task An_identity_the_administrator_linked_signs_in()
    {
        await using var _ = await StartAsync();
        var id = await ProviderAsync();
        using var browser = new UserBrowser(host);
        // Not linked yet: the user is told the identifier to give their administrator, and nothing else happens.
        Assert.Equal("/user#signin=not_linked", await SignInAsync(browser, id, claims: Email(Address)));
        // The identifier comes from the server, never from the address bar, which anyone can write.
        Assert.Equal("subject-anna", await UnlinkedAsync(browser));
        Assert.Null(await UnlinkedAsync(browser));
        Assert.Contains(browser.SetCookies, x => x.StartsWith("__Host-rystem-mail-unlinked=subject-anna", StringComparison.Ordinal) &&
            x.Contains("httponly", StringComparison.OrdinalIgnoreCase) && x.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase));
        Assert.Null(await browser.SessionAsync());
        Assert.Equal(0, await Count("mail_identity_links"));

        Assert.Equal(HttpStatusCode.Created, await LinkAsync(id, "subject-anna"));

        var notice = (await InboxAsync())[^1].TextBody!;
        Assert.Contains(provider.Issuer, notice);
        Assert.Contains("by an administrator", notice);
        Assert.Equal("/user#signin=ok", await SignInAsync(browser, id));
        var session = (await browser.SessionAsync())!.Value;
        Assert.Equal((Address, "identity_provider"), (session.GetProperty("address").GetString(), session.GetProperty("method").GetString()));
        Assert.False(browser.Cookies.ContainsKey(UserBrowser.State));
        var (status, created) = await browser.PostAsync("app-passwords", new { name = "Phone", scopes = new[] { "imap" } });
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Contains("identity provider", (await InboxAsync())[^1].TextBody!);
    }

    [Fact]
    public async Task A_verified_address_links_on_first_use_only_when_the_organization_allows_it()
    {
        await using var _ = await StartAsync();
        var id = await ProviderAsync(linkByEmail: true);
        using var browser = new UserBrowser(host);

        Assert.Equal("/user#signin=ok", await SignInAsync(browser, id, claims: Email("ANNA@mail.test")));

        Assert.Equal(1, await Count("mail_identity_links", $"principal_id = '{anna}' AND subject = 'subject-anna' AND created_by = 'email'"));
        var notice = Assert.Single(await InboxAsync()).TextBody!;
        Assert.Contains("when you signed in", notice);
        // Once linked, the claim no longer matters.
        using var again = new UserBrowser(host);
        Assert.Equal("/user#signin=ok", await SignInAsync(again, id));
        // Another identity claiming the same address takes nothing over.
        using var other = new UserBrowser(host);
        Assert.Equal("/user#signin=not_linked", await SignInAsync(other, id, "subject-mallory", Email(Address)));
        Assert.Equal("subject-mallory", await UnlinkedAsync(other));
        Assert.Equal(1, await Count("mail_identity_links"));
    }

    [Fact]
    public async Task An_identity_the_administrator_unlinked_does_not_link_itself_again()
    {
        await using var _ = await StartAsync();
        var id = await ProviderAsync(linkByEmail: true);
        using var browser = new UserBrowser(host);
        Assert.Equal("/user#signin=ok", await SignInAsync(browser, id, claims: Email(Address)));
        var link = (await ReadAsync(admin, $"{Admin}/users/{anna}/identities")).GetProperty("identities")[0].GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(admin, $"{Admin}/identities/{link}/delete", new { })).Status);

        using var again = new UserBrowser(host);
        Assert.Equal("/user#signin=not_linked", await SignInAsync(again, id, claims: Email(Address)));
        Assert.Equal(0, await Count("mail_identity_links"));

        // The administrator can still decide otherwise.
        Assert.Equal(HttpStatusCode.Created, await LinkAsync(id, "subject-anna"));
        Assert.Equal("/user#signin=ok", await SignInAsync(again, id));
    }

    [Theory]
    [InlineData("off")]
    [InlineData("unverified")]
    [InlineData("other-address")]
    [InlineData("no-claim")]
    [InlineData("subject-of-another")]
    public async Task No_account_is_linked_unless_the_proof_is_exact(string fault)
    {
        await using var _ = await StartAsync();
        var bob = await lab.PrincipalAsync(tenant, "bob");
        await lab.MailboxAsync(tenant, domain, "bob@mail.test", bob);
        var id = await ProviderAsync(linkByEmail: fault != "off");
        if (fault == "subject-of-another") Assert.Equal(HttpStatusCode.Created, await LinkAsync(id, "subject-anna", bob));
        using var browser = new UserBrowser(host);
        var claims = fault switch
        {
            "unverified" => Email(Address, false), "other-address" => Email("bob@mail.test"), "no-claim" => null,
            _ => Email(Address)
        };

        var target = await SignInAsync(browser, id, claims: claims);

        Assert.Equal("/user#signin=not_linked", target);
        Assert.Null(await browser.SessionAsync());
        Assert.Equal(0, await Count("mail_identity_links", $"principal_id = '{anna}'"));
    }

    [Theory]
    [InlineData("no-cookie")]
    [InlineData("other-state")]
    [InlineData("other-browser")]
    [InlineData("replayed")]
    [InlineData("expired")]
    [InlineData("issuer")]
    [InlineData("nonce")]
    [InlineData("code")]
    [InlineData("error")]
    public async Task A_callback_that_does_not_belong_to_this_browser_signs_nobody_in(string fault)
    {
        await using var _ = await StartAsync();
        var id = await ProviderAsync();
        await LinkAsync(id, "subject-anna");
        using var browser = new UserBrowser(host);
        var url = await BeginAsync(browser, id);
        var code = provider.Authorize(url, nonce: fault == "nonce" ? "another-nonce" : null);
        var query = $"code={code}&state={StateOf(url)}";
        switch (fault)
        {
            case "no-cookie": browser.Cookies.Clear(); break;
            case "other-state": query = $"code={code}&state={new string('a', 43)}"; break;
            case "other-browser":
                // An attacker's own sign-in pushed into the victim's browser.
                using (var attacker = new UserBrowser(host))
                {
                    var theirs = await BeginAsync(attacker, id);
                    query = $"code={provider.Authorize(theirs)}&state={StateOf(theirs)}";
                }
                break;
            case "replayed":
                var cookie = browser.Cookies[UserBrowser.State];
                Assert.Equal("/user#signin=ok", await ReturnAsync(browser, query));
                browser.Cookies.Clear();
                browser.Cookies[UserBrowser.State] = cookie;
                await lab.ExecuteAsync("DELETE FROM mail_user_sessions");
                break;
            case "expired": await lab.ExecuteAsync("UPDATE mail_oidc_attempts SET expires_at = clock_timestamp() - interval '1 second'"); break;
            case "issuer": query += "&iss=" + Uri.EscapeDataString("https://id.fabrikam.test/v2.0"); break;
            case "code": query = $"code=nope&state={StateOf(url)}"; break;
            case "error": query = $"error=access_denied&state={StateOf(url)}"; break;
        }

        var target = await ReturnAsync(browser, query);

        Assert.Equal("/user#signin=failed", target);
        Assert.False(browser.Cookies.ContainsKey(UserBrowser.Session));
        Assert.Equal(0, await Count("mail_user_sessions"));
    }

    [Fact]
    public async Task A_provider_that_is_down_is_reported_as_unavailable()
    {
        await using var _ = await StartAsync();
        var id = await ProviderAsync();
        provider.Down = true;
        using var browser = new UserBrowser(host);

        var (status, body) = await browser.PostAsync("oidc/start", new { address = Address, providerId = id });

        Assert.Equal((HttpStatusCode.Conflict, "sign_in_unavailable"), (status, body.GetProperty("code").GetString()));
    }

    [Fact]
    public async Task A_start_from_another_site_or_for_another_organization_is_refused()
    {
        await using var _ = await StartAsync();
        var id = await ProviderAsync();
        var (_, fabrikam) = await TenantAsync(host, admin, "Fabrikam");
        var foreign = await ProviderAsync(by: fabrikam, issuer: "https://id.fabrikam.test/v2.0");
        using var browser = new UserBrowser(host);

        Assert.Equal(HttpStatusCode.Forbidden,
            (await browser.PostAsync("oidc/start", new { address = Address, providerId = id }, origin: "https://evil.example")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsync("oidc/start", new { address = Address, providerId = foreign })).Status);
        Assert.Equal(0, await Count("mail_oidc_attempts"));
    }

    [Fact]
    public async Task Removing_the_link_or_the_provider_ends_the_sessions_it_opened()
    {
        await using var _ = await StartAsync();
        var id = await ProviderAsync();
        await LinkAsync(id, "subject-anna");
        using var browser = new UserBrowser(host);
        await SignInAsync(browser, id);
        Assert.NotNull(await browser.SessionAsync());

        var listed = (await ReadAsync(admin, $"{Admin}/users/{anna}/identities")).GetProperty("identities");
        var link = Assert.Single(listed.EnumerateArray());
        Assert.Equal(("subject-anna", "Contoso ID"), (link.GetProperty("subject").GetString(), link.GetProperty("providerName").GetString()));
        Assert.Equal(HttpStatusCode.NoContent,
            (await SendAsync(admin, $"{Admin}/identities/{link.GetProperty("id").GetGuid()}/delete", new { })).Status);

        Assert.Null(await browser.SessionAsync());
    }

    [Fact]
    public async Task Disabling_the_provider_ends_the_sessions_it_opened()
    {
        await using var _ = await StartAsync();
        var id = await ProviderAsync();
        await LinkAsync(id, "subject-anna");
        using var browser = new UserBrowser(host);
        await SignInAsync(browser, id);

        await lab.ExecuteAsync("UPDATE mail_identity_providers SET enabled = false");

        Assert.Null(await browser.SessionAsync());
    }
}
