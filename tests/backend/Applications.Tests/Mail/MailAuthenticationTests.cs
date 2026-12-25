using System.Net;
using Npgsql;
using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Domains.Mail.Authentication;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Who a mail client is (009-US-01): app passwords, scopes, revocation and throttling on a role that can
/// only run the four functions it needs.</summary>
public sealed class MailAuthenticationTests : PostgresHostFixture
{
    private const string Address = "anna@mail.test";
    private static readonly IPAddress Home = IPAddress.Parse("198.51.100.7"), Elsewhere = IPAddress.Parse("203.0.113.66");
    private MailLab lab = null!;
    private PostgresMailCredentialStore store = null!;
    private MailAuthenticationService authentication = null!;
    private Guid tenant, principal;
    private string role = "";

    private static CancellationToken Ct => CancellationToken.None;

    private async Task<IAsyncDisposable> SetUpAsync()
    {
        lab = await MailLab.CreateAsync(ScopedConnection, schema);
        role = await lab.RoleAsync("rystem_mail_auth");
        store = new(role);
        await store.ValidateAsync(Ct);
        authentication = new(store);
        tenant = await lab.TenantAsync();
        var domain = await lab.DomainAsync(tenant, "mail.test");
        principal = await lab.PrincipalAsync(tenant);
        await lab.MailboxAsync(tenant, domain, Address, principal);
        return new Cleanup(this);
    }

    private sealed class Cleanup(MailAuthenticationTests test) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await test.store.DisposeAsync();
            await test.lab.DisposeAsync();
        }
    }

    private Task<MailAuthResult> SignInAsync(string password, MailScopes scope = MailScopes.Imap, IPAddress? source = null,
        string address = Address) => authentication.AuthenticateAsync(address, password, scope, source ?? Home, Ct);

    [Fact]
    public async Task The_app_password_of_a_user_signs_them_in_with_any_case_of_their_address()
    {
        await using var _ = await SetUpAsync();
        var (credential, password) = await lab.AppPasswordAsync(tenant, principal);

        var result = await SignInAsync(password, address: "Anna@MAIL.test");

        Assert.Equal(MailAuthStatus.Success, result.Status);
        Assert.Equal(new MailIdentity(tenant, principal, credential, Address), result.Identity);
        Assert.Equal("imap", await lab.ScalarAsync<string>("SELECT last_used_protocol FROM mail_app_passwords"));
        Assert.True(await authentication.IsCurrentAsync(result.Identity!, MailScopes.Imap, Ct));
        // A client that opens many connections spends no failure budget.
        for (var i = 0; i < 15; i++) Assert.Equal(MailAuthStatus.Success, (await SignInAsync(password)).Status);
    }

    [Fact]
    public async Task An_app_password_is_refused_outside_its_scope()
    {
        await using var _ = await SetUpAsync();
        var (_, password) = await lab.AppPasswordAsync(tenant, principal, scopes: MailScopes.Imap);

        Assert.Equal(MailAuthStatus.Failed, (await SignInAsync(password, MailScopes.Smtp)).Status);
        Assert.Equal(MailAuthStatus.Success, (await SignInAsync(password, MailScopes.Imap)).Status);
    }

    [Theory]
    [InlineData("UPDATE mail_app_passwords SET revoked_at = clock_timestamp()")]
    [InlineData("UPDATE mail_app_passwords SET expires_at = clock_timestamp() - interval '1 second'")]
    [InlineData("UPDATE mail_principals SET enabled = false")]
    [InlineData("UPDATE tenants SET active = false")]
    [InlineData("UPDATE mail_mailboxes SET enabled = false")]
    [InlineData("UPDATE email_domains SET enabled = false, verified_until = NULL")]
    public async Task Revocation_and_suspension_end_both_new_and_open_sessions(string change)
    {
        await using var _ = await SetUpAsync();
        var (_, password) = await lab.AppPasswordAsync(tenant, principal);
        var identity = (await SignInAsync(password)).Identity!;

        await lab.ExecuteAsync(change);

        Assert.False(await authentication.IsCurrentAsync(identity, MailScopes.Imap, Ct));
        Assert.Equal(MailAuthStatus.Failed, (await SignInAsync(password)).Status);
    }

    [Theory]
    [InlineData("nobody@mail.test")]
    [InlineData("anna@other.test")]
    [InlineData("not an address")]
    [InlineData("")]
    public async Task An_unknown_login_is_refused_like_a_wrong_password(string address)
    {
        await using var _ = await SetUpAsync();
        var (_, password) = await lab.AppPasswordAsync(tenant, principal);

        var result = await SignInAsync(password, address: address);

        Assert.Equal(new MailAuthResult(MailAuthStatus.Failed), result);
    }

    [Fact]
    public async Task A_shared_mailbox_address_and_another_users_password_sign_nobody_in()
    {
        await using var _ = await SetUpAsync();
        var other = await lab.PrincipalAsync(tenant, "bruno");
        var (_, password) = await lab.AppPasswordAsync(tenant, other);

        Assert.Equal(MailAuthStatus.Failed, (await SignInAsync(password)).Status);
    }

    [Theory]
    [InlineData(Address)]
    [InlineData("nobody@mail.test")]
    public async Task Ten_failures_throttle_that_source_and_account_on_every_node_whether_or_not_it_exists(string address)
    {
        await using var _ = await SetUpAsync();
        var (_, password) = await lab.AppPasswordAsync(tenant, principal);
        for (var i = 0; i < 10; i++)
            Assert.Equal(MailAuthStatus.Failed, (await SignInAsync("wrong", source: Elsewhere, address: address)).Status);
        await using var secondStore = new PostgresMailCredentialStore(role);
        var secondNode = new MailAuthenticationService(secondStore);

        var result = await secondNode.AuthenticateAsync(address, password, MailScopes.Imap, Elsewhere, Ct);

        Assert.Equal(MailAuthStatus.Throttled, result.Status);
        Assert.Null(result.Identity);
        // The owner elsewhere is not affected.
        Assert.Equal(MailAuthStatus.Success, (await SignInAsync(password)).Status);
        // Throttles forget after their window.
        await lab.ExecuteAsync("UPDATE mail_auth_failures SET window_start = window_start - interval '16 minutes'");
        Assert.NotEqual(MailAuthStatus.Throttled, (await secondNode.AuthenticateAsync(address, password, MailScopes.Imap, Elsewhere, Ct)).Status);
    }

    [Fact]
    public async Task A_distributed_attack_on_one_account_does_not_lock_out_a_source_it_knows()
    {
        await using var _ = await SetUpAsync();
        var (_, password) = await lab.AppPasswordAsync(tenant, principal);
        Assert.Equal(MailAuthStatus.Success, (await SignInAsync(password)).Status);
        for (var source = 0; source < 10; source++)
            for (var i = 0; i < 10; i++)
                await SignInAsync("wrong", source: IPAddress.Parse($"203.0.113.{source + 1}"));

        Assert.Equal(MailAuthStatus.Throttled, (await SignInAsync(password, source: IPAddress.Parse("192.0.2.200"))).Status);
        Assert.Equal(MailAuthStatus.Success, (await SignInAsync(password)).Status);
    }

    [Fact]
    public async Task One_source_cannot_try_many_accounts()
    {
        await using var _ = await SetUpAsync();
        var (_, password) = await lab.AppPasswordAsync(tenant, principal);
        for (var i = 0; i < 100; i++)
            await SignInAsync("wrong", source: Elsewhere, address: $"user{i}@mail.test");

        Assert.Equal(MailAuthStatus.Throttled, (await SignInAsync(password, source: Elsewhere)).Status);
        // Nothing readable says which accounts or sources were counted.
        Assert.Equal(0L, await lab.ScalarAsync<long>(
            "SELECT count(*) FROM mail_auth_failures WHERE length(key) <> 32"));
    }

    [Fact]
    public async Task A_throttled_source_leaves_no_row_for_each_account_it_tries()
    {
        await using var _ = await SetUpAsync();
        for (var i = 0; i < 100; i++) await SignInAsync("wrong", source: Elsewhere, address: $"user{i}@mail.test");
        const string rows = "SELECT count(*) FROM mail_auth_failures";
        var before = await lab.ScalarAsync<long>(rows);

        for (var i = 100; i < 150; i++)
            Assert.Equal(MailAuthStatus.Throttled, (await SignInAsync("wrong", source: Elsewhere, address: $"user{i}@mail.test")).Status);

        Assert.Equal(before, await lab.ScalarAsync<long>(rows));
    }

    [Fact]
    public async Task Old_counts_are_pruned_also_while_a_source_is_throttled()
    {
        await using var _ = await SetUpAsync();
        for (var i = 0; i < 100; i++) await SignInAsync("wrong", source: Elsewhere, address: $"user{i}@mail.test");
        await lab.ExecuteAsync("""
            INSERT INTO mail_auth_failures(key, window_start, failures)
            SELECT sha256(int4send(i)), clock_timestamp() - interval '2 hours', 1 FROM generate_series(1, 5) i
            """);

        Assert.Equal(MailAuthStatus.Throttled, (await SignInAsync("wrong", source: Elsewhere)).Status);

        Assert.Equal(0L, await lab.ScalarAsync<long>(
            "SELECT count(*) FROM mail_auth_failures WHERE window_start < clock_timestamp() - interval '1 hour'"));
    }

    [Theory]
    [InlineData("rystem_mail_auth_lookup", "text,text", true)]
    [InlineData("rystem_mail_auth_lookup", "text,text", false)]
    [InlineData("rystem_mail_auth_succeeded", "bytea,bytea,bytea,uuid,uuid,text", true)]
    public async Task An_attempt_that_could_not_be_judged_is_given_back(string function, string arguments, bool right)
    {
        await using var _ = await SetUpAsync();
        var (_, password) = await lab.AppPasswordAsync(tenant, principal);
        await lab.ExecuteAsync($"ALTER FUNCTION {function}({arguments}) RENAME TO unavailable_function");
        // Well formed, so that it is looked up.
        var guess = right ? password : AppPassword.Create().Text;
        for (var i = 0; i < 15; i++) await Assert.ThrowsAsync<PostgresException>(() => SignInAsync(guess));
        await lab.ExecuteAsync($"ALTER FUNCTION unavailable_function({arguments}) RENAME TO {function}");

        Assert.Equal(MailAuthStatus.Success, (await SignInAsync(password)).Status);
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM mail_auth_failures WHERE failures > 0"));
    }

    [Fact]
    public void Password_hashing_leaves_a_processor_to_everything_else() =>
        Assert.Equal(Math.Max(1, Environment.ProcessorCount - 1), MailAuthenticationService.ConcurrentHashes);

    [Fact]
    public async Task The_authentication_role_reads_no_table_and_no_other_role_can_use_its_functions()
    {
        await using var _ = await SetUpAsync();
        await using var db = NpgsqlDataSource.Create(role);
        foreach (var table in new[] { "mail_app_passwords", "mail_addresses", "mail_principals", "mail_auth_failures" })
        {
            await using var command = db.CreateCommand($"SELECT 1 FROM {table} LIMIT 1");
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteScalarAsync())).SqlState);
        }
        await using var other = NpgsqlDataSource.Create(await lab.RoleAsync("rystem_mail_access"));
        await using var lookup = other.CreateCommand("SELECT * FROM rystem_mail_auth_lookup('anna@mail.test', 'aaaaaaaa')");
        Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => lookup.ExecuteNonQueryAsync())).SqlState);
        await using var wrong = new PostgresMailCredentialStore(await lab.RoleAsync("rystem_mail_maintenance"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => wrong.ValidateAsync(Ct));
    }
}
