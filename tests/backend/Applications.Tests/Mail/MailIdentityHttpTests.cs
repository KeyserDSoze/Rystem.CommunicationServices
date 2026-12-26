using System.Net;
using System.Text.Json;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>The identity providers and linked identities an organization administrator configures (009-FR-004,
/// FR-005).</summary>
public sealed class MailIdentityHttpTests : UserPageFixture
{
    private const string Providers = Admin + "/identity-providers";

    private object Body(string name = "Contoso ID", string? issuer = null, string? clientId = "web-client",
        string[]? audiences = null, string[]? algorithms = null, bool linkByEmail = false, bool enabled = true) => new
    {
        name, issuer = issuer ?? provider.Issuer, clientId, audiences = audiences ?? ["api://mail"],
        requiredScope = "mail.access", algorithms = algorithms ?? ["RS256"], linkByEmail, enabled
    };

    [Fact]
    public async Task An_administrator_configures_reads_changes_and_removes_a_provider()
    {
        await using var _ = await StartAsync();
        var id = await ProviderAsync();

        var read = await ReadAsync(admin, Providers);
        Assert.Equal("https://localhost/api/user/oidc/callback", read.GetProperty("redirectUri").GetString());
        var listed = Assert.Single(read.GetProperty("providers").EnumerateArray());
        Assert.Equal(("Contoso ID", provider.Issuer, "web-client", "mail.access", false, true),
            (listed.GetProperty("name").GetString(), listed.GetProperty("issuer").GetString(),
                listed.GetProperty("clientId").GetString(), listed.GetProperty("requiredScope").GetString(),
                listed.GetProperty("linkByEmail").GetBoolean(), listed.GetProperty("enabled").GetBoolean()));

        var (check, result) = await SendAsync(admin, $"{Providers}/{id}/check", new { });
        Assert.Equal((HttpStatusCode.OK, true), (check, result.GetProperty("reachable").GetBoolean()));
        provider.Down = true;
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(admin, $"{Providers}/{id}", Body("Renamed", linkByEmail: true))).Status);
        // The issuer identifies the linked identities: it cannot change.
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(admin, $"{Providers}/{id}", Body(issuer: "https://id.fabrikam.test"))).Status);
        Assert.Equal("Renamed", (await ReadAsync(admin, Providers)).GetProperty("providers")[0].GetProperty("name").GetString());

        await LinkAsync(id, "subject-anna");
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(admin, $"{Providers}/{id}/delete", new { })).Status);
        Assert.Empty((await ReadAsync(admin, Providers)).GetProperty("providers").EnumerateArray());
        Assert.Empty((await ReadAsync(admin, $"{Admin}/users/{anna}/identities")).GetProperty("identities").EnumerateArray());
        Assert.Equal(4L, await lab.ScalarAsync<long>(
            "SELECT count(*) FROM mail_audit WHERE action IN ('identity_provider.created','identity_provider.changed','identity_provider.removed','identity.linked')"));
    }

    [Theory]
    [InlineData("issuer", "http://id.contoso.test")]
    [InlineData("algorithm", "HS256")]
    [InlineData("name", "")]
    [InlineData("empty", "")]
    public async Task An_unsafe_provider_is_refused(string fault, string value)
    {
        await using var _ = await StartAsync();
        var body = fault switch
        {
            "issuer" => Body(issuer: value), "algorithm" => Body(algorithms: [value]), "name" => Body(value),
            _ => Body(clientId: null, audiences: [])
        };

        var (status, _) = await SendAsync(admin, Providers, body);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Empty((await ReadAsync(admin, Providers)).GetProperty("providers").EnumerateArray());
    }

    [Fact]
    public async Task An_organization_has_at_most_three_providers_with_different_issuers()
    {
        await using var _ = await StartAsync();
        await ProviderAsync();
        var (status, body) = await SendAsync(admin, Providers, Body("Again"));
        Assert.Equal((HttpStatusCode.Conflict, "already_exists"), (status, body.GetProperty("code").GetString()));
        for (var i = 0; i < 2; i++)
            Assert.Equal(HttpStatusCode.Created, (await SendAsync(admin, Providers, Body("P" + i, $"https://id{i}.contoso.test"))).Status);

        (status, body) = await SendAsync(admin, Providers, Body("Fourth", "https://id4.contoso.test"));

        Assert.Equal((HttpStatusCode.Conflict, "limit_reached"), (status, body.GetProperty("code").GetString()));
    }

    [Fact]
    public async Task Another_organization_reaches_neither_providers_nor_users()
    {
        await using var _ = await StartAsync();
        var id = await ProviderAsync();
        await LinkAsync(id, "subject-anna");
        var link = (await ReadAsync(admin, $"{Admin}/users/{anna}/identities")).GetProperty("identities")[0].GetProperty("id").GetGuid();
        var (_, fabrikam) = await TenantAsync(host, admin, "Fabrikam");
        var theirs = await ProviderAsync(by: fabrikam);

        Assert.Single((await ReadAsync(fabrikam, Providers)).GetProperty("providers").EnumerateArray());
        foreach (var (path, body) in new (string, object)[]
        {
            ($"{Providers}/{id}", Body("Taken")), ($"{Providers}/{id}/delete", new { }), ($"{Providers}/{id}/check", new { }),
            ($"{Admin}/users/{anna}/identities", new { providerId = theirs, subject = "subject-mallory" }),
            ($"{Admin}/users/{anna}/invitations", new { }), ($"{Admin}/identities/{link}/delete", new { })
        })
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(fabrikam, path, body)).Status);
        // Their provider links none of another organization's users.
        var bob = await lab.PrincipalAsync(tenant, "bob");
        Assert.Equal(HttpStatusCode.NotFound, await LinkAsync(theirs, "subject-bob", bob));
        Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM mail_identity_links"));
    }

    [Fact]
    public async Task A_subject_is_linked_to_one_user_and_a_user_once_per_provider()
    {
        await using var _ = await StartAsync();
        var id = await ProviderAsync();
        var bob = await lab.PrincipalAsync(tenant, "bob");
        await lab.MailboxAsync(tenant, domain, "bob@mail.test", bob);
        Assert.Equal(HttpStatusCode.Created, await LinkAsync(id, "subject-anna"));

        Assert.Equal(HttpStatusCode.Conflict, await LinkAsync(id, "subject-anna", bob));
        Assert.Equal(HttpStatusCode.Conflict, await LinkAsync(id, "subject-other"));
        Assert.Equal(HttpStatusCode.BadRequest, await LinkAsync(id, "", bob));
    }

    [Fact]
    public async Task A_user_who_cannot_be_told_gets_no_link_and_no_code()
    {
        await using var _ = await StartAsync();
        var id = await ProviderAsync();
        var carol = await lab.PrincipalAsync(tenant, "carol");

        var (status, body) = await SendAsync(admin, $"{Admin}/users/{carol}/invitations", new { });
        Assert.Equal((HttpStatusCode.Conflict, "mail_user_without_mailbox"), (status, body.GetProperty("code").GetString()));
        Assert.Equal(HttpStatusCode.Conflict, await LinkAsync(id, "subject-carol", carol));
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM mail_user_invitations"));
    }

    [Fact]
    public async Task Changes_need_the_csrf_token_and_a_session()
    {
        await using var _ = await StartAsync();
        var anonymous = host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        using var listed = await anonymous.GetAsync(Providers);
        Assert.Equal(HttpStatusCode.Unauthorized, listed.StatusCode);
        foreach (var path in new[] { Providers, $"{Admin}/users/{anna}/invitations", $"{Admin}/users/{anna}/identities" })
        {
            using var response = await anonymous.PostAsync(path, System.Net.Http.Json.JsonContent.Create(new { }));
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }
}
