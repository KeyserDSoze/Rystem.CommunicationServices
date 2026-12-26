using System.Text;
using MailKit.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Rystem.CommunicationServices.MailHost.Tests.Smtp;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;
using static Rystem.CommunicationServices.MailHost.Tests.Submission.SubmissionWorld;

namespace Rystem.CommunicationServices.MailHost.Tests.Submission;

/// <summary>Sending after a sign-in with a token of the organization's identity provider (009-FR-004, FR-007).</summary>
[Collection("DKIM signing")]
public sealed class SubmissionTokenTests : SubmissionHostFixture
{
    private readonly FakeIdentityProvider provider = new();
    private readonly ShiftedClock clock = new();

    private static string Response(string mechanism, string token) => Base64(mechanism == "OAUTHBEARER"
        ? $"n,a={Address},\u0001auth=Bearer {token}\u0001\u0001" : $"user={Address}\u0001auth=Bearer {token}\u0001\u0001");

    private string Token(string subject = "subject-anna", int padding = 0) => provider.Token(subject, lifetime: TimeSpan.FromMinutes(30),
        claims: padding == 0 ? null : new() { ["groups"] = new string('g', padding) });

    private async Task<WebApplicationFactory<Program>> HostAsync(SubmissionWorld world,
        params (string Key, string? Value)[] changes)
    {
        await TokenSignIn.LinkAsync(world.Lab.Mail, world.Lab.Tenant, world.Lab.Principal, provider);
        var host = TokenSignIn.With(world.Start(changes), provider, clock);
        host.CreateClient().Dispose();
        return host;
    }

    [Theory]
    [InlineData("OAUTHBEARER", false, 0)]
    [InlineData("OAUTHBEARER", true, 4000)]
    [InlineData("XOAUTH2", false, 4000)]
    [InlineData("XOAUTH2", true, 0)]
    public async Task A_token_signs_in_and_sends(string mechanism, bool continuation, int padding)
    {
        await using var world = await WorldAsync();
        await using var host = await HostAsync(world);
        await using var wire = await world.SecuredAsync(host);
        Assert.Contains("AUTH PLAIN LOGIN OAUTHBEARER XOAUTH2", await wire.CommandAsync("EHLO client.example"));
        var response = Response(mechanism, Token(padding: padding));

        if (continuation)
        {
            Assert.StartsWith("334", await wire.CommandAsync("AUTH " + mechanism));
            Assert.StartsWith("235 2.7.0 ", await wire.CommandAsync(response));
        }
        else Assert.StartsWith("235 2.7.0 ", await wire.CommandAsync($"AUTH {mechanism} {response}"));

        Assert.StartsWith("250 ", await SendAsync(wire, SubmissionLab.Message()));
        Assert.Equal(1L, await world.QueuedAsync());
    }

    [Theory]
    [InlineData("OAUTHBEARER")]
    [InlineData("XOAUTH2")]
    public async Task A_refused_token_is_answered_with_the_error_of_RFC_7628(string mechanism)
    {
        await using var world = await WorldAsync();
        await using var host = await HostAsync(world);
        await using var wire = await world.SecuredAsync(host);

        var challenge = await wire.CommandAsync($"AUTH {mechanism} {Response(mechanism, Token("subject-nobody"))}");
        Assert.StartsWith("334 ", challenge);
        Assert.Equal("{\"status\":\"invalid_token\"}",
            Encoding.UTF8.GetString(Convert.FromBase64String(challenge[4..].Trim())));
        Assert.StartsWith("535 5.7.8 ", await wire.CommandAsync("AQ=="));
        Assert.StartsWith("530 ", await wire.CommandAsync($"MAIL FROM:<{Address}>"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MailKit_signs_in_with_a_token(bool google)
    {
        await using var world = await WorldAsync();
        await using var host = await HostAsync(world);
        using var client = await world.ClientAsync(host, implicitTls: true);
        await client.DisconnectAsync(true);
        using var other = await world.ClientAsync(host, implicitTls: false,
            google ? new SaslMechanismOAuth2(Address, Token()) : new SaslMechanismOAuthBearer(Address, Token()));

        Assert.True(other.IsAuthenticated);
    }

    [Fact]
    public async Task A_session_ends_when_its_token_does()
    {
        await using var world = await WorldAsync();
        await using var host = await HostAsync(world, ("Submission:RevalidateSeconds", "1"));
        await using var wire = await world.SecuredAsync(host);
        Assert.StartsWith("235 ", await wire.CommandAsync("AUTH XOAUTH2 " + Response("XOAUTH2", Token())));

        clock.Offset = TimeSpan.FromHours(1);

        Assert.StartsWith("421 ", await wire.ReplyAsync());
        await wire.ClosedAsync();
    }

    [Fact]
    public async Task A_long_line_is_only_allowed_to_sign_in()
    {
        await using var world = await WorldAsync();
        await using var host = await HostAsync(world);
        await using var wire = await world.SecuredAsync(host);

        await wire.SendAsync("NOOP " + new string('a', 2000) + "\r\n");

        Assert.StartsWith("500 5.5.6 ", await wire.ReplyAsync());
        await wire.ClosedAsync();
    }
}
