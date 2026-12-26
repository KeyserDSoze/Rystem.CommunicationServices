using System.Text;
using MailKit.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;
using Rystem.CommunicationServices.MailHost.Tests.Smtp;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Imap;

/// <summary>Signing in with a token of the organization's identity provider (009-FR-004, FR-005, FR-007, AC-02).</summary>
[Collection("DKIM signing")]
public sealed class ImapTokenTests : ImapHostFixture
{
    private readonly FakeIdentityProvider provider = new();
    private readonly ShiftedClock clock = new();

    private static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
    private static string OAuthBearer(string user, string token) => Base64($"n,a={user},\u0001auth=Bearer {token}\u0001\u0001");
    private static string XOAuth2(string user, string token) => Base64($"user={user}\u0001auth=Bearer {token}\u0001\u0001");
    private static string Response(string mechanism, string token, string user = ImapWorld.Address) =>
        mechanism == "OAUTHBEARER" ? OAuthBearer(user, token) : XOAuth2(user, token);

    // As long as a large token of a real provider: many claims.
    private string Token(string subject = "subject-anna", int padding = 0) => provider.Token(subject, lifetime: TimeSpan.FromMinutes(30),
        claims: padding == 0 ? null : new() { ["groups"] = new string('g', padding) });

    private async Task<WebApplicationFactory<Program>> HostAsync(ImapWorld world, ILoggerProvider? log = null,
        params (string Key, string? Value)[] changes)
    {
        await TokenSignIn.LinkAsync(world.Lab, world.Tenant, world.Anna, provider);
        var host = TokenSignIn.With(world.Start(log, changes), provider, clock);
        host.CreateClient().Dispose();
        return host;
    }

    private sealed class Provider(CapturedLog log) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => log;
        public void Dispose() { }
    }

    [Theory]
    [InlineData("OAUTHBEARER", false, 0)]
    [InlineData("OAUTHBEARER", true, 0)]
    [InlineData("XOAUTH2", false, 0)]
    [InlineData("XOAUTH2", true, 4000)]
    public async Task A_token_signs_in_with_either_mechanism(string mechanism, bool continuation, int padding)
    {
        await using var world = await WorldAsync();
        await using var host = await HostAsync(world);
        await using var wire = await world.WireAsync(host);
        var response = Response(mechanism, Token(padding: padding));
        List<string> answer;
        if (!continuation) answer = await wire.CommandAsync("a", $"AUTHENTICATE {mechanism} {response}");
        else
        {
            Assert.Equal("+ ", (await wire.CommandAsync("a", $"AUTHENTICATE {mechanism}"))[^1]);
            await wire.SendAsync(response + "\r\n");
            answer = await wire.UntilAsync("a");
        }

        Assert.StartsWith("a OK [CAPABILITY ", Assert.Single(answer));
        Assert.Contains("EXISTS", await wire.RunAsync("SELECT INBOX"));
    }

    [Theory]
    [InlineData("OAUTHBEARER")]
    [InlineData("XOAUTH2")]
    public async Task A_refused_token_is_answered_with_the_error_of_RFC_7628(string mechanism)
    {
        await using var world = await WorldAsync();
        await using var host = await HostAsync(world);
        await using var wire = await world.WireAsync(host);

        var challenge = (await wire.CommandAsync("a", $"AUTHENTICATE {mechanism} {Response(mechanism, Token("subject-nobody"))}"))[^1];
        Assert.StartsWith("+ ", challenge);
        Assert.Equal("{\"status\":\"invalid_token\"}", Encoding.UTF8.GetString(Convert.FromBase64String(challenge[2..])));
        await wire.SendAsync("AQ==\r\n");
        Assert.Equal("a NO [AUTHENTICATIONFAILED] Authentication failed", Assert.Single(await wire.UntilAsync("a")));
        Assert.StartsWith("b BAD ", (await wire.CommandAsync("b", "SELECT INBOX"))[^1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MailKit_signs_in_with_a_token(bool google)
    {
        await using var world = await WorldAsync();
        await using var host = await HostAsync(world);
        using var client = await world.ConnectClientAsync(host);
        Assert.Contains("OAUTHBEARER", client.AuthenticationMechanisms);
        Assert.Contains("XOAUTH2", client.AuthenticationMechanisms);

        await client.AuthenticateAsync(google ? new SaslMechanismOAuth2(ImapWorld.Address, Token())
            : new SaslMechanismOAuthBearer(ImapWorld.Address, Token()));

        Assert.True(client.IsAuthenticated);
        await client.NoOpAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MailKit_is_refused_a_token_of_nobody(bool google)
    {
        await using var world = await WorldAsync();
        await using var host = await HostAsync(world);
        using var client = await world.ConnectClientAsync(host);
        var token = Token("subject-nobody");

        await Assert.ThrowsAsync<AuthenticationException>(() => client.AuthenticateAsync(google
            ? new SaslMechanismOAuth2(ImapWorld.Address, token) : new SaslMechanismOAuthBearer(ImapWorld.Address, token)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_session_ends_when_its_token_does(bool commands)
    {
        await using var world = await WorldAsync();
        await using var host = await HostAsync(world, changes: ("Imap:RevalidateSeconds", commands ? "30" : "1"));
        await using var wire = await world.WireAsync(host);
        Assert.StartsWith("a OK ", (await wire.CommandAsync("a", "AUTHENTICATE XOAUTH2 " + XOAuth2(ImapWorld.Address, Token())))[^1]);

        clock.Offset = TimeSpan.FromHours(1);
        if (commands) await wire.SendAsync("b CREATE after-expiry\r\n");

        Assert.StartsWith("* BYE ", await wire.ResponseAsync());
        await wire.ClosedAsync();
        Assert.Equal(0L, await world.Lab.ScalarAsync<long>("SELECT count(*) FROM mail_folders WHERE name='after-expiry'"));
    }

    [Fact]
    public async Task Removing_the_link_ends_the_session_and_the_app_password_still_works()
    {
        await using var world = await WorldAsync();
        await using var host = await HostAsync(world, changes: ("Imap:RevalidateSeconds", "0"));
        await using var wire = await world.WireAsync(host);
        Assert.StartsWith("a OK ", (await wire.CommandAsync("a", "AUTHENTICATE XOAUTH2 " + XOAuth2(ImapWorld.Address, Token())))[^1]);

        await world.Lab.ExecuteAsync("DELETE FROM mail_identity_links");
        await wire.SendAsync("b NOOP\r\n");

        Assert.StartsWith("* BYE ", await wire.ResponseAsync());
        await using var other = await world.SignedInAsync(host);
    }

    [Fact]
    public async Task No_token_address_or_subject_is_logged()
    {
        var log = new CapturedLog();
        await using var world = await WorldAsync();
        await using var host = await HostAsync(world, new Provider(log));
        var (good, bad) = (Token(), Token("subject-nobody"));
        await using (var wire = await world.WireAsync(host))
        {
            await wire.CommandAsync("a", "AUTHENTICATE XOAUTH2 " + XOAuth2(ImapWorld.Address, bad));
            await wire.SendAsync("AQ==\r\n");
            await wire.UntilAsync("a");
            Assert.StartsWith("b OK ", (await wire.CommandAsync("b", "AUTHENTICATE XOAUTH2 " + XOAuth2(ImapWorld.Address, good)))[^1]);
        }

        var everything = string.Join('\n', log.Lines);
        foreach (var secret in new[] { good, bad, good.Split('.')[2], "subject-", "anna" })
            Assert.DoesNotContain(secret, everything, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("AUTHENTICATE OAUTHBEARER !!!!", "a BAD ")]
    [InlineData("AUTHENTICATE OAUTHBEARER YQ==", "a NO [AUTHENTICATIONFAILED] ")]
    [InlineData("AUTHENTICATE XOAUTH2 YQ==", "a NO [AUTHENTICATIONFAILED] ")]
    [InlineData("AUTHENTICATE CRAM-MD5", "a NO [CANNOT] ")]
    public async Task A_malformed_exchange_signs_nobody_in(string command, string answer)
    {
        await using var world = await WorldAsync();
        await using var host = await HostAsync(world);
        await using var wire = await world.WireAsync(host);

        Assert.StartsWith(answer, (await wire.CommandAsync("a", command))[^1]);
    }
}
