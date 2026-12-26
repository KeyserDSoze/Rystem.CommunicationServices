using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Domains.Mail.Authentication;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Rystem.CommunicationServices.MailHost.Smtp;
using Rystem.CommunicationServices.MailHost.Tests.Smtp;
using Xunit;
using static Rystem.CommunicationServices.MailHost.Tests.Submission.SubmissionWorld;

namespace Rystem.CommunicationServices.MailHost.Tests.Submission;

/// <summary>A session ends when what allowed it is taken away, at its next command or within a minute, also when it
/// sends nothing that would need it (009-AC-04).</summary>
public sealed class SubmissionRevocationTests : SubmissionHostFixture
{
    private const string Revoke = "UPDATE mail_app_passwords SET revoked_at = clock_timestamp()";

    public static TheoryData<string> Revocations => new()
    {
        Revoke,
        "UPDATE mail_principals SET enabled = false",
        "UPDATE tenants SET active = false",
        "UPDATE mail_mailboxes SET enabled = false"
    };

    [Theory]
    [MemberData(nameof(Revocations))]
    public async Task A_revoked_session_that_only_waits_is_ended(string revocation)
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Submission:RevalidateSeconds", "1"));
        await using var wire = await world.SignedInAsync(host);

        await world.Lab.Mail.ExecuteAsync(revocation);

        Assert.StartsWith("421 4.7.0 ", await UnaskedAsync(wire));
        await wire.ClosedAsync();
    }

    [Theory]
    [InlineData("NOOP")]
    [InlineData("RSET")]
    [InlineData("RCPT TO:<another@example.org>")]
    public async Task A_revoked_session_that_goes_on_with_harmless_commands_is_ended(string command)
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Submission:RevalidateSeconds", "1"));
        await using var wire = await world.SignedInAsync(host);
        Assert.StartsWith("250 ", await wire.CommandAsync($"MAIL FROM:<{Address}>"));

        await world.Lab.Mail.ExecuteAsync(Revoke);

        var waited = Stopwatch.StartNew();
        string answer;
        while ((answer = await wire.CommandAsync(command)).StartsWith('2') && waited.Elapsed < TimeSpan.FromSeconds(6))
            await Task.Delay(200);
        Assert.StartsWith("421 4.7.0 ", answer);
        await wire.ClosedAsync();
    }

    [Fact]
    public async Task A_revoked_session_that_is_still_sending_its_message_is_ended()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Submission:RevalidateSeconds", "1"));
        await using var wire = await world.SignedInAsync(host);
        Assert.StartsWith("250 ", await wire.CommandAsync($"MAIL FROM:<{Address}>"));
        Assert.StartsWith("250 ", await wire.CommandAsync("RCPT TO:<first@example.org>"));
        Assert.StartsWith("354 ", await wire.CommandAsync("DATA"));
        await wire.SendAsync("Subject: never finished\r\n");

        await world.Lab.Mail.ExecuteAsync(Revoke);

        Assert.StartsWith("421 4.7.0 ", await UnaskedAsync(wire));
        await wire.ClosedAsync();
        Assert.Equal(0L, await world.QueuedAsync());
    }

    [Fact]
    public async Task A_session_that_may_still_send_stays()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Submission:RevalidateSeconds", "1"));
        await using var wire = await world.SignedInAsync(host);

        await Task.Delay(TimeSpan.FromSeconds(2.5));

        Assert.StartsWith("250 ", await wire.CommandAsync("NOOP"));
    }

    [Fact]
    public async Task Commands_do_not_each_ask_the_database()
    {
        await using var world = await WorldAsync();
        var counting = new Counting();
        await using var first = world.Start();
        await using var host = first.WithWebHostBuilder(x => x.ConfigureTestServices(services =>
            services.AddSingleton<IMailAuthenticator>(provider =>
            {
                counting.Inner = new MailAuthenticationService(provider.GetRequiredService<PostgresMailCredentialStore>());
                return counting;
            })));
        host.CreateClient().Dispose();
        await using var wire = await world.SignedInAsync(host);

        for (var i = 0; i < 20; i++) Assert.StartsWith("250 ", await wire.CommandAsync(i % 2 == 0 ? "NOOP" : "RSET"));

        Assert.Equal((1, 0), (counting.SignIns, counting.Checks));
    }

    [Fact]
    public async Task A_session_that_cannot_be_checked_for_too_long_is_ended()
    {
        var authentication = new Unreliable(() => throw new TimeoutException());
        await using var server = await SmtpServer.StartAsync(Quick, tls: true, authentication: authentication);
        await using var wire = await SignedInAsync(server);

        Assert.StartsWith("421 4.3.0 ", await UnaskedAsync(wire));
        await wire.ClosedAsync();
        Assert.True(authentication.Checks > 1);
    }

    [Fact]
    public async Task A_check_that_fails_once_does_not_end_a_session()
    {
        var failed = false;
        var authentication = new Unreliable(() =>
        {
            if (failed) return true;
            failed = true;
            throw new TimeoutException();
        });
        await using var server = await SmtpServer.StartAsync(Quick, tls: true, authentication: authentication);
        await using var wire = await SignedInAsync(server);

        await Task.Delay(TimeSpan.FromSeconds(1.5));

        Assert.StartsWith("250 ", await wire.CommandAsync("NOOP"));
        Assert.True(authentication.Checks > 1);
    }

    /// <summary>What the server says without having been asked.</summary>
    private static async Task<string> UnaskedAsync(Wire wire)
    {
        var reply = wire.ReplyAsync();
        Assert.True(await Task.WhenAny(reply, Task.Delay(TimeSpan.FromSeconds(6))) == reply, "The session was not ended.");
        return await reply;
    }

    private static SmtpProfile Quick => SmtpServer.Profile with
    {
        Revalidate = TimeSpan.FromMilliseconds(100), UncheckedGrace = TimeSpan.FromMilliseconds(700),
        SignInFailureDelay = TimeSpan.Zero
    };

    private static async Task<Wire> SignedInAsync(SmtpServer server)
    {
        var wire = await server.GreetedAsync();
        Assert.StartsWith("220 ", await wire.CommandAsync("STARTTLS"));
        await wire.SecureAsync(server.Root);
        Assert.StartsWith("250", await wire.CommandAsync("EHLO client.example"));
        Assert.StartsWith("235 ", await wire.CommandAsync("AUTH PLAIN " + Plain("user@mail.test", "secret")));
        return wire;
    }

    private sealed class Unreliable(Func<bool> check) : ISmtpAuthentication
    {
        private int checks;
        public int Checks => checks;

        public Task<SmtpSignIn> SignInAsync(string user, string secret, IPAddress client, CancellationToken ct) =>
            Task.FromResult(new SmtpSignIn(SmtpSignInResult.Success, new FakeMailHandler(), Current: _ =>
            {
                Interlocked.Increment(ref checks);
                return Task.FromResult(check());
            }));
    }

    private sealed class Counting : IMailAuthenticator
    {
        public IMailAuthenticator Inner = null!;
        public int SignIns, Checks;

        public Task<MailAuthResult> AuthenticateAsync(string user, string secret, MailScopes scope, IPAddress source,
            CancellationToken ct)
        {
            Interlocked.Increment(ref SignIns);
            return Inner.AuthenticateAsync(user, secret, scope, source, ct);
        }

        public Task<MailAuthResult> AuthenticateTokenAsync(string user, string token, MailScopes scope, IPAddress source,
            CancellationToken ct)
        {
            Interlocked.Increment(ref SignIns);
            return Inner.AuthenticateTokenAsync(user, token, scope, source, ct);
        }

        public Task<bool> IsCurrentAsync(MailIdentity identity, MailScopes scope, CancellationToken ct)
        {
            Interlocked.Increment(ref Checks);
            return Inner.IsCurrentAsync(identity, scope, ct);
        }
    }
}
