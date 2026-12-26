using System.Net;
using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Domains.Mail.Authentication;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Rystem.CommunicationServices.Infrastructures.Mail.Identity;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Mail programs signing in with a token of the organization's identity provider (009-FR-004, FR-005,
/// FR-007, AC-02), on the role that can only run its functions.</summary>
public sealed class MailTokenAuthenticationTests : PostgresHostFixture
{
    private const string Address = "anna@mail.test";
    private static readonly IPAddress Home = IPAddress.Parse("198.51.100.7");
    private readonly FakeIdentityProvider provider = new();
    private readonly TestClock clock = new();
    private MailLab lab = null!;
    private PostgresMailCredentialStore store = null!;
    private MailAuthenticationService authentication = null!;
    private Guid tenant, principal, providerId, link;

    private static CancellationToken Ct => CancellationToken.None;

    private async Task<IAsyncDisposable> SetUpAsync()
    {
        lab = await MailLab.CreateAsync(ScopedConnection, schema);
        store = new(await lab.RoleAsync("rystem_mail_auth"));
        await store.ValidateAsync(Ct);
        authentication = new(store, new OidcProviderClient(provider, clock), clock);
        tenant = await lab.TenantAsync();
        var domain = await lab.DomainAsync(tenant, "mail.test");
        principal = await lab.PrincipalAsync(tenant);
        await lab.MailboxAsync(tenant, domain, Address, principal);
        providerId = await ProviderAsync(tenant);
        link = await LinkAsync(tenant, principal, providerId, "subject-anna");
        return new Cleanup(this);
    }

    private sealed class Cleanup(MailTokenAuthenticationTests test) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await test.store.DisposeAsync();
            await test.lab.DisposeAsync();
        }
    }

    private async Task<Guid> ProviderAsync(Guid organization, string? issuer = null)
    {
        var id = Guid.NewGuid();
        await lab.ExecuteAsync($"""
            INSERT INTO mail_identity_providers(tenant_id,id,name,issuer,client_id,audiences,required_scope,algorithms)
            VALUES ('{organization}','{id}','Contoso','{issuer ?? provider.Issuer}','web-client',ARRAY['api://mail'],'mail.access',ARRAY['RS256'])
            """);
        return id;
    }

    private async Task<Guid> LinkAsync(Guid organization, Guid user, Guid from, string subject)
    {
        var id = Guid.NewGuid();
        await lab.ExecuteAsync($"""
            INSERT INTO mail_identity_links(tenant_id,id,principal_id,provider_id,subject,created_by)
            VALUES ('{organization}','{id}','{user}','{from}','{subject}','administrator')
            """);
        return id;
    }

    private string Token(string subject = "subject-anna", TimeSpan? lifetime = null) =>
        provider.Token(subject, now: clock.GetUtcNow(), lifetime: lifetime);

    private Task<MailAuthResult> SignInAsync(string token, string address = Address, MailScopes scope = MailScopes.Imap) =>
        authentication.AuthenticateTokenAsync(address, token, scope, Home, Ct);

    [Fact]
    public async Task A_token_of_a_linked_identity_signs_its_user_in_until_it_expires()
    {
        await using var _ = await SetUpAsync();

        var result = await SignInAsync(Token(lifetime: TimeSpan.FromMinutes(5)), "Anna@MAIL.test", MailScopes.Smtp);

        Assert.Equal(MailAuthStatus.Success, result.Status);
        var identity = result.Identity!;
        Assert.Equal((tenant, principal, link, Address), (identity.TenantId, identity.PrincipalId, identity.CredentialId, identity.Address));
        Assert.InRange((identity.Expires!.Value - clock.GetUtcNow()).TotalMinutes, 4.9, 5.1);
        Assert.True(await authentication.IsCurrentAsync(identity, MailScopes.Imap, Ct));
        Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM mail_identity_links WHERE last_used_at IS NOT NULL"));

        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.False(await authentication.IsCurrentAsync(identity, MailScopes.Imap, Ct));
    }

    [Theory]
    [InlineData("unlinked")]
    [InlineData("other-user")]
    [InlineData("disabled-provider")]
    [InlineData("expired")]
    [InlineData("audience")]
    [InlineData("unknown-issuer")]
    [InlineData("unknown-address")]
    [InlineData("disabled-user")]
    [InlineData("not-a-token")]
    public async Task Anything_else_is_the_same_failure(string fault)
    {
        await using var _ = await SetUpAsync();
        var token = Token();
        var address = Address;
        switch (fault)
        {
            case "unlinked": token = Token("subject-nobody"); break;
            case "other-user":
                var bob = await lab.PrincipalAsync(tenant, "bob");
                var domain = await lab.ScalarAsync<Guid>("SELECT id FROM email_domains");
                await lab.MailboxAsync(tenant, domain, "bob@mail.test", bob);
                address = "bob@mail.test";
                break;
            case "disabled-provider": await lab.ExecuteAsync("UPDATE mail_identity_providers SET enabled = false"); break;
            case "expired": token = provider.Token(now: clock.GetUtcNow().AddHours(-1)); break;
            case "audience": token = provider.Token(audience: "api://other", now: clock.GetUtcNow()); break;
            case "unknown-issuer": token = provider.Token(issuer: "https://id.fabrikam.test", now: clock.GetUtcNow()); break;
            case "unknown-address": address = "nobody@mail.test"; break;
            case "disabled-user": await lab.ExecuteAsync("UPDATE mail_principals SET enabled = false"); break;
            case "not-a-token": token = "abc.def.ghi"; break;
        }

        var result = await SignInAsync(token, address);

        Assert.Equal((MailAuthStatus.Failed, null), (result.Status, result.Identity));
    }

    [Fact]
    public async Task A_token_of_one_organization_never_opens_an_address_of_another()
    {
        await using var _ = await SetUpAsync();
        // Another organization trusts the same issuer and links the same subject to its own user.
        var other = await lab.TenantAsync("Fabrikam");
        var domain = await lab.DomainAsync(other, "fabrikam.test");
        var eve = await lab.PrincipalAsync(other, "eve");
        await lab.MailboxAsync(other, domain, "eve@fabrikam.test", eve);
        var theirs = await ProviderAsync(other, "https://id.fabrikam.test");
        await LinkAsync(other, eve, theirs, "subject-anna");

        // Their provider says nothing about our address, and ours nothing about theirs.
        Assert.Equal(MailAuthStatus.Failed, (await SignInAsync(Token(), "eve@fabrikam.test")).Status);
        Assert.Equal(MailAuthStatus.Failed, (await SignInAsync(
            provider.Token(issuer: "https://id.fabrikam.test", now: clock.GetUtcNow()), Address)).Status);
        Assert.Equal(MailAuthStatus.Success, (await SignInAsync(Token())).Status);
    }

    [Theory]
    [InlineData("DELETE FROM mail_identity_links")]
    [InlineData("UPDATE mail_identity_providers SET enabled = false")]
    [InlineData("UPDATE mail_principals SET enabled = false")]
    [InlineData("UPDATE mail_mailboxes SET enabled = false")]
    [InlineData("UPDATE tenants SET active = false")]
    public async Task Removing_access_ends_an_open_session(string change)
    {
        await using var _ = await SetUpAsync();
        var identity = (await SignInAsync(Token())).Identity!;

        await lab.ExecuteAsync(change);

        Assert.False(await authentication.IsCurrentAsync(identity, MailScopes.Imap, Ct));
    }

    [Fact]
    public async Task Token_failures_are_throttled_with_the_passwords_and_an_unreachable_provider_costs_nothing()
    {
        await using var _ = await SetUpAsync();
        provider.Down = true;
        for (var i = 0; i < 12; i++) Assert.Equal(MailAuthStatus.Unavailable, (await SignInAsync(Token())).Status);
        provider.Down = false;
        clock.Advance(TimeSpan.FromMinutes(1));
        for (var i = 0; i < 10; i++) Assert.Equal(MailAuthStatus.Failed, (await SignInAsync(Token("subject-nobody"))).Status);

        Assert.Equal(MailAuthStatus.Throttled, (await SignInAsync(Token())).Status);
        var (_, password) = await lab.AppPasswordAsync(tenant, principal);
        Assert.Equal(MailAuthStatus.Throttled, (await authentication.AuthenticateAsync(Address, password, MailScopes.Imap, Home, Ct)).Status);
    }

    [Fact]
    public async Task Without_token_support_every_token_is_refused()
    {
        await using var _ = await SetUpAsync();

        var result = await new MailAuthenticationService(store).AuthenticateTokenAsync(Address, Token(), MailScopes.Imap, Home, Ct);

        Assert.Equal(MailAuthStatus.Failed, result.Status);
    }
}
