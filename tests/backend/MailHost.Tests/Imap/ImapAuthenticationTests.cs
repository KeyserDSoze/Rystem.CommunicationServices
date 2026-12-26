using System.Text;
using MailKit.Net.Imap;
using MailKit.Security;
using Rystem.CommunicationServices.Domains.Mail.Authentication;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Imap;

/// <summary>Signing in and staying signed in (009-US-01, AC-01, AC-03, AC-04).</summary>
[Collection("DKIM signing")]
public sealed class ImapAuthenticationTests : ImapHostFixture
{
    private const string Signed = "OK [CAPABILITY IMAP4rev1 LITERAL- SASL-IR ID IDLE NAMESPACE UNSELECT CHILDREN UIDPLUS MOVE " +
        "SPECIAL-USE QUOTA QUOTA=RES-STORAGE QUOTA=RES-MESSAGE APPENDLIMIT=26214400] Signed in";

    private static string Plain(string user, string secret) => Convert.ToBase64String(Encoding.UTF8.GetBytes($"\0{user}\0{secret}"));

    [Theory]
    [InlineData("login")]
    [InlineData("initial-response")]
    [InlineData("continuation")]
    public async Task Each_mechanism_signs_in_and_names_what_is_offered(string way)
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.WireAsync(host);
        List<string> answer;
        if (way == "login") answer = await wire.CommandAsync("a", $"LOGIN {ImapWorld.Address} {world.Password}");
        else if (way == "initial-response")
            answer = await wire.CommandAsync("a", "AUTHENTICATE PLAIN " + Plain(ImapWorld.Address, world.Password));
        else
        {
            Assert.Equal("+ ", (await wire.CommandAsync("a", "AUTHENTICATE PLAIN"))[^1]);
            await wire.SendAsync(Plain(ImapWorld.Address, world.Password) + "\r\n");
            answer = await wire.UntilAsync("a");
        }
        Assert.Equal("a " + Signed, Assert.Single(answer));
        Assert.Contains("APPENDLIMIT=26214400", (await wire.CommandAsync("b", "CAPABILITY"))[0]);
        // Signing in twice is not a command of a signed-in session.
        Assert.StartsWith("c BAD ", (await wire.CommandAsync("c", $"LOGIN {ImapWorld.Address} {world.Password}"))[^1]);
        Assert.Equal("imap", await world.Lab.ScalarAsync<string>("SELECT last_used_protocol FROM mail_app_passwords"));
    }

    [Fact]
    public async Task A_cancelled_or_malformed_exchange_signs_nobody_in()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.WireAsync(host);
        Assert.Equal("+ ", (await wire.CommandAsync("a", "AUTHENTICATE PLAIN"))[^1]);
        await wire.SendAsync("*\r\n");
        Assert.StartsWith("a BAD ", (await wire.UntilAsync("a"))[^1]);
        Assert.StartsWith("b BAD ", (await wire.CommandAsync("b", "AUTHENTICATE PLAIN !!!!"))[^1]);
        Assert.StartsWith("c BAD ", (await wire.CommandAsync("c", "AUTHENTICATE PLAIN YQ="))[^1]);
        Assert.StartsWith("d NO [CANNOT] ", (await wire.CommandAsync("d", "AUTHENTICATE CRAM-MD5 YQ=="))[^1]);
        Assert.StartsWith("e NO [AUTHENTICATIONFAILED] ", (await wire.CommandAsync("e", "AUTHENTICATE PLAIN ="))[^1]);
        Assert.StartsWith("f BAD ", (await wire.CommandAsync("f", "SELECT INBOX"))[^1]);
    }

    [Theory]
    [InlineData(ImapWorld.Address, "rym_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("nobody@mail.test", null)]
    [InlineData("anna@elsewhere.test", null)]
    [InlineData("not-an-address", "x")]
    public async Task A_failure_says_nothing_about_the_account_and_three_end_the_connection(string user, string? secret)
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.WireAsync(host);
        for (var i = 0; i < 3; i++)
            Assert.Equal($"a{i} NO [AUTHENTICATIONFAILED] Authentication failed",
                Assert.Single(await wire.CommandAsync($"a{i}", $"LOGIN \"{user}\" \"{secret ?? world.Password}\"")));
        Assert.StartsWith("* BYE ", await wire.ResponseAsync());
        await wire.ClosedAsync();
    }

    [Theory]
    [InlineData(ImapWorld.Address)]
    [InlineData("nobody@mail.test")]
    public async Task Too_many_failures_are_throttled_alike_for_known_and_unknown_accounts(string user)
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        for (var connection = 0; connection < 5; connection++)
        {
            await using var guesser = await world.WireAsync(host);
            for (var i = 0; i < 2; i++)
                Assert.Contains("[AUTHENTICATIONFAILED]", (await guesser.CommandAsync($"a{i}", $"LOGIN {user} wrong"))[^1]);
        }
        await using var wire = await world.WireAsync(host);
        Assert.Equal("z NO [LIMIT] Too many attempts, try again later",
            Assert.Single(await wire.CommandAsync("z", $"LOGIN {user} {world.Password}")));
    }

    [Fact]
    public async Task An_app_password_without_the_imap_scope_is_refused()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        var (_, submissionOnly) = await world.Lab.AppPasswordAsync(world.Tenant, world.Anna, MailScopes.Smtp);
        using var client = await world.ConnectClientAsync(host);
        await Assert.ThrowsAsync<AuthenticationException>(() => client.AuthenticateAsync(ImapWorld.Address, submissionOnly));
    }

    [Fact]
    public async Task MailKit_signs_in_and_out()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        using var client = await world.ClientAsync(host, user: "Anna@MAIL.test");
        Assert.True(client.IsAuthenticated);
        Assert.True(client.Capabilities.HasFlag(ImapCapabilities.Idle | ImapCapabilities.UidPlus));
        await client.NoOpAsync();
        await client.DisconnectAsync(true);
    }

    [Fact]
    public async Task A_principal_holds_a_bounded_number_of_sessions()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Imap:MaximumConnectionsPerPrincipal", "2"));
        await using var first = await world.SignedInAsync(host);
        await using var second = await world.SignedInAsync(host);
        await using var third = await world.WireAsync(host);
        var login = $"LOGIN {ImapWorld.Address} {world.Password}";
        Assert.Equal("a NO [LIMIT] Too many connections", Assert.Single(await third.CommandAsync("a", login)));
        await first.RunAsync("LOGOUT");
        await first.ClosedAsync();
        Assert.StartsWith("b OK ", (await third.CommandAsync("b", login))[^1]);
    }

    public static TheoryData<string> Revocations => new()
    {
        "UPDATE mail_app_passwords SET revoked_at = clock_timestamp()",
        "UPDATE mail_principals SET enabled = false",
        "UPDATE tenants SET active = false",
        "UPDATE mail_mailboxes SET enabled = false",
        "UPDATE email_domains SET enabled = false, verified_until = NULL"
    };

    [Theory]
    [MemberData(nameof(Revocations))]
    public async Task A_revoked_session_ends_at_its_next_command(string revocation)
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Imap:RevalidateSeconds", "0"));
        await using var wire = await world.SignedInAsync(host);
        await wire.RunAsync("SELECT INBOX");
        await world.Lab.ExecuteAsync(revocation);
        await wire.SendAsync("a CREATE after-revocation\r\n");
        Assert.StartsWith("* BYE ", await wire.ResponseAsync());
        await wire.ClosedAsync();
        Assert.Equal(0L, await world.Lab.ScalarAsync<long>("SELECT count(*) FROM mail_folders WHERE name='after-revocation'"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_revoked_session_that_only_waits_is_ended_too(bool idling)
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Imap:RevalidateSeconds", "1"));
        await using var wire = await world.SignedInAsync(host);
        if (idling) Assert.StartsWith("+", (await wire.CommandAsync("i", "IDLE"))[^1]);
        await world.Lab.ExecuteAsync("UPDATE mail_app_passwords SET revoked_at = clock_timestamp()");
        Assert.StartsWith("* BYE ", await wire.ResponseAsync());
        await wire.ClosedAsync();
    }
}
