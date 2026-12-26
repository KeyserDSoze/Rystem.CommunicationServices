using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Rystem.CommunicationServices.MailHost.Submission;
using Rystem.CommunicationServices.MailHost.Tests.Smtp;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;
using static Rystem.CommunicationServices.MailHost.Tests.Submission.SubmissionWorld;

namespace Rystem.CommunicationServices.MailHost.Tests.Submission;

/// <summary>The submission listeners byte by byte: TLS before any credential, sign-in, what a signed-in user is
/// refused, and data that tries to be something else (009-US-03, 008-FR-025).</summary>
[Collection("DKIM signing")]
public sealed class SubmissionProtocolTests : SubmissionHostFixture
{
    [Fact]
    public async Task Without_TLS_no_credential_and_no_mail_is_accepted()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.ConnectAsync(host);

        var offered = await wire.CommandAsync("EHLO client.example");
        foreach (var extension in new[] { "SIZE 10485760", "PIPELINING", "8BITMIME", "ENHANCEDSTATUSCODES", "STARTTLS" })
            Assert.Contains(extension, offered);
        Assert.DoesNotContain("AUTH", offered);
        foreach (var command in new[] { "AUTH PLAIN " + Plain(Address, world.Password), "AUTH LOGIN" })
            Assert.StartsWith("538 5.7.11 ", await wire.CommandAsync(command));
        foreach (var command in new[] { $"MAIL FROM:<{Address}>", "RCPT TO:<first@example.org>", "DATA" })
            Assert.StartsWith("530 5.7.0 ", await wire.CommandAsync(command));

        Assert.StartsWith("220 ", await wire.CommandAsync("STARTTLS"));
        await wire.SecureAsync(world.Root, HostName);
        offered = await wire.CommandAsync("EHLO client.example");
        Assert.Contains("AUTH PLAIN LOGIN", offered);
        Assert.DoesNotContain("STARTTLS", offered);
        Assert.StartsWith("530 5.7.0 ", await wire.CommandAsync($"MAIL FROM:<{Address}>"));
    }

    [Fact]
    public async Task Plaintext_sent_together_with_STARTTLS_ends_the_connection()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.ConnectAsync(host);

        await wire.SendAsync($"STARTTLS\r\nAUTH PLAIN {Plain(Address, world.Password)}\r\n");

        await wire.ClosedAsync();
    }

    [Fact]
    public async Task The_implicit_TLS_port_speaks_only_TLS()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using (var plain = await RawAsync(host, implicitTls: true))
        {
            await plain.SendAsync("EHLO client.example\r\n");
            Assert.DoesNotContain("220", await plain.ReplyAsync());
        }
        await using var wire = await RawAsync(host, implicitTls: true);
        await wire.SecureAsync(world.Root, HostName);
        Assert.StartsWith("220 " + HostName, await wire.ReplyAsync());
        var offered = await wire.CommandAsync("EHLO client.example");
        Assert.Contains("AUTH PLAIN LOGIN", offered);
        Assert.DoesNotContain("STARTTLS", offered);
        Assert.StartsWith("235 2.7.0 ", await wire.CommandAsync("AUTH PLAIN " + Plain(Address, world.Password)));
    }

    [Theory]
    [InlineData("initial")]
    [InlineData("challenge")]
    [InlineData("login")]
    [InlineData("login-initial")]
    public async Task A_user_signs_in_with_PLAIN_or_LOGIN(string form)
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.SecuredAsync(host);

        string reply;
        switch (form)
        {
            case "initial":
                reply = await wire.CommandAsync("auth plain " + Plain(Address, world.Password));
                break;
            case "challenge":
                Assert.Equal("334 ", await wire.CommandAsync("AUTH PLAIN"));
                reply = await wire.CommandAsync(Plain(Address, world.Password));
                break;
            case "login":
                Assert.Equal("334 VXNlcm5hbWU6", await wire.CommandAsync("AUTH LOGIN"));
                Assert.Equal("334 UGFzc3dvcmQ6", await wire.CommandAsync(Base64(Address)));
                reply = await wire.CommandAsync(Base64(world.Password));
                break;
            default:
                Assert.Equal("334 UGFzc3dvcmQ6", await wire.CommandAsync("AUTH LOGIN " + Base64(Address)));
                reply = await wire.CommandAsync(Base64(world.Password));
                break;
        }

        Assert.StartsWith("235 2.7.0 ", reply);
        Assert.StartsWith("503 5.5.1 ", await wire.CommandAsync("AUTH PLAIN " + Plain(Address, world.Password)));
        Assert.DoesNotContain("AUTH", await wire.CommandAsync("EHLO client.example"));
        Assert.StartsWith("250 ", await wire.CommandAsync($"MAIL FROM:<{Address}>"));
    }

    [Theory]
    [InlineData("AUTH CRAM-MD5", null, "504 5.5.4 ")]
    [InlineData("AUTH", null, "501 5.5.4 ")]
    [InlineData("AUTH PLAIN !!!!", null, "501 5.5.2 ")]
    [InlineData("AUTH PLAIN", "*", "501 5.7.0 ")]
    [InlineData("AUTH LOGIN", "*", "501 5.7.0 ")]
    [InlineData("AUTH LOGIN", "not base64", "501 5.5.2 ")]
    public async Task A_broken_exchange_signs_nobody_in(string command, string? answer, string expected)
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.SecuredAsync(host);

        var reply = await wire.CommandAsync(command);
        if (answer is not null) reply = await wire.CommandAsync(answer);

        Assert.StartsWith(expected, reply);
        Assert.StartsWith("530 ", await wire.CommandAsync($"MAIL FROM:<{Address}>"));
    }

    [Fact]
    public async Task Three_failed_attempts_end_the_connection_with_a_growing_delay()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Submission:AuthenticationFailureDelayMilliseconds", "200"));
        await using var wire = await world.SecuredAsync(host);
        var watch = Stopwatch.StartNew();

        // A wrong password, an account that does not exist and an app password that may only read mail.
        var (_, reading) = await world.Lab.Mail.AppPasswordAsync(world.Lab.Tenant, world.Lab.Principal,
            Domains.Mail.Authentication.MailScopes.Imap);
        var replies = new List<string>();
        foreach (var (user, password) in new[] { (Address, "wrong-password"), ("nobody@mail.test", world.Password), (Address, reading) })
            replies.Add(await wire.CommandAsync("AUTH PLAIN " + Plain(user, password)));

        Assert.All(replies, x => Assert.StartsWith("535 5.7.8 ", x));
        Assert.Single(replies.Distinct());
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(1100), watch.Elapsed.ToString());
        Assert.StartsWith("421 4.7.0 ", await wire.ReplyAsync());
        await wire.ClosedAsync();
    }

    [Fact]
    public async Task A_user_holds_a_limited_number_of_connections()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Submission:MaximumConnectionsPerPrincipal", "1"));
        var first = await world.SignedInAsync(host);

        await using (var second = await world.SecuredAsync(host))
        {
            Assert.StartsWith("421 4.7.0 ", await second.CommandAsync("AUTH PLAIN " + Plain(Address, world.Password)));
            await second.ClosedAsync();
        }
        Assert.StartsWith("221 ", await first.CommandAsync("QUIT"));
        await first.ClosedAsync();
        await first.DisposeAsync();
        await using var third = await world.SignedInAsync(host);
    }

    [Fact]
    public async Task A_user_sends_only_as_an_address_of_their_own_in_envelope_and_header()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.SignedInAsync(host);

        Assert.StartsWith("553 5.7.1 ", await wire.CommandAsync("MAIL FROM:<ceo@mail.test>"));
        Assert.StartsWith("553 5.7.1 ", await wire.CommandAsync("MAIL FROM:<>"));
        Assert.StartsWith("550 5.7.1 ", await SendAsync(wire, SubmissionLab.Message(from: "ceo@mail.test")));
        Assert.StartsWith("550 5.7.1 ", await SendAsync(wire, SubmissionLab.Message("From: ceo@mail.test\r\n")));
        Assert.Equal(0L, await world.QueuedAsync());
        Assert.StartsWith("250 2.0.0 ", await SendAsync(wire, SubmissionLab.Message()));
        Assert.Equal(1L, await world.QueuedAsync());
    }

    [Fact]
    public async Task A_suspended_subscription_is_refused_with_the_reason()
    {
        await using var world = await WorldAsync();
        await world.Lab.Mail.ExecuteAsync(
            $"INSERT INTO marketplace_subscriptions(subscription_id,tenant_id,state) VALUES ('sub-1','{world.Lab.Tenant}','suspended')");
        await using var host = world.Start();
        await using var wire = await world.SignedInAsync(host);

        var reply = await wire.CommandAsync($"MAIL FROM:<{Address}>");

        Assert.StartsWith("550 5.7.1 ", reply);
        Assert.Contains("subscription", reply);
        Assert.Equal(0L, await world.QueuedAsync());
    }

    [Fact]
    public async Task Recipients_sizes_and_parameters_are_checked_at_once()
    {
        await using var world = await WorldAsync();
        await world.Lab.Mail.ExecuteAsync(
            $"INSERT INTO email_recipient_suppressions(tenant_id,address,actor_id) VALUES ('{world.Lab.Tenant}','gone@example.org','{world.Lab.Delivery.AdminId}')");
        await using var host = world.Start();
        await using var wire = await world.SignedInAsync(host);

        Assert.StartsWith("552 5.3.4 ", await wire.CommandAsync($"MAIL FROM:<{Address}> SIZE=10485761"));
        Assert.StartsWith("555 5.5.4 ", await wire.CommandAsync($"MAIL FROM:<{Address}> SMTPUTF8"));
        Assert.StartsWith("250 ", await wire.CommandAsync($"MAIL FROM:<{Address}> SIZE=100 BODY=7BIT AUTH=<>"));
        Assert.StartsWith("550 5.7.1 ", await wire.CommandAsync("RCPT TO:<gone@example.org>"));
        for (var i = 0; i < 20; i++)
            Assert.StartsWith("250 2.1.5 ", await wire.CommandAsync($"RCPT TO:<r{i}@example.org>"));
        Assert.StartsWith("452 4.5.3 ", await wire.CommandAsync("RCPT TO:<r20@example.org>"));
        Assert.Equal(0L, await world.QueuedAsync());
    }

    [Fact]
    public async Task Pipelined_commands_are_answered_in_order_and_several_messages_share_a_session()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.SignedInAsync(host);

        await wire.SendAsync($"MAIL FROM:<{Address}>\r\nRCPT TO:<first@example.org>\r\nDATA\r\n");
        Assert.StartsWith("250 ", await wire.ReplyAsync());
        Assert.StartsWith("250 ", await wire.ReplyAsync());
        Assert.StartsWith("354 ", await wire.ReplyAsync());
        await wire.SendAsync(SubmissionLab.Message());
        Assert.StartsWith("250 2.0.0 ", await wire.CommandAsync("."));
        Assert.StartsWith("250 2.0.0 ", await SendAsync(wire, SubmissionLab.Message()));
        Assert.Equal(2L, await world.QueuedAsync());
    }

    [Theory]
    [InlineData("\n.\n")]
    [InlineData("\n.\r\n")]
    [InlineData("\r.\r\n")]
    [InlineData("\r\n.\r\r\n")]
    public async Task A_false_end_of_data_ends_the_session_and_queues_nothing(string marker)
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.SignedInAsync(host);
        Assert.StartsWith("250 ", await wire.CommandAsync($"MAIL FROM:<{Address}>"));
        Assert.StartsWith("250 ", await wire.CommandAsync("RCPT TO:<first@example.org>"));
        Assert.StartsWith("354 ", await wire.CommandAsync("DATA"));

        await wire.SendAsync(SubmissionLab.Message(body: "a" + marker + "MAIL FROM:<sender@mail.test>\r\n") );

        Assert.StartsWith("554 5.6.0 ", await wire.ReplyAsync());
        await wire.ClosedAsync();
        Assert.Equal(0L, await world.QueuedAsync());
    }

    [Theory]
    [InlineData("before-mail")]
    [InlineData("before-data-end")]
    public async Task A_credential_revoked_during_a_session_sends_nothing_more(string when)
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.SignedInAsync(host);
        Task RevokeAsync() => world.Lab.Mail.ExecuteAsync("UPDATE mail_app_passwords SET revoked_at=clock_timestamp()");

        if (when == "before-mail")
        {
            await RevokeAsync();
            Assert.StartsWith("421 4.7.0 ", await wire.CommandAsync($"MAIL FROM:<{Address}>"));
        }
        else
        {
            Assert.StartsWith("250 ", await wire.CommandAsync($"MAIL FROM:<{Address}>"));
            Assert.StartsWith("250 ", await wire.CommandAsync("RCPT TO:<first@example.org>"));
            Assert.StartsWith("354 ", await wire.CommandAsync("DATA"));
            await wire.SendAsync(SubmissionLab.Message());
            await RevokeAsync();
            Assert.StartsWith("421 4.7.0 ", await wire.CommandAsync("."));
        }

        await wire.ClosedAsync();
        Assert.Equal(0L, await world.QueuedAsync());
    }

    [Fact]
    public async Task What_cannot_be_committed_is_answered_as_temporary()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.SignedInAsync(host);
        await world.Lab.Mail.ExecuteAsync("ALTER TABLE email_send_tenant_budget RENAME TO unavailable_budget");

        Assert.StartsWith("451 ", await wire.CommandAsync($"MAIL FROM:<{Address}>"));
        await world.Lab.Mail.ExecuteAsync("ALTER TABLE unavailable_budget RENAME TO email_send_tenant_budget");
        Assert.StartsWith("250 ", await wire.CommandAsync($"MAIL FROM:<{Address}>"));
        Assert.StartsWith("250 ", await wire.CommandAsync("RCPT TO:<first@example.org>"));
        Assert.StartsWith("354 ", await wire.CommandAsync("DATA"));
        await wire.SendAsync(SubmissionLab.Message());
        await world.Lab.Mail.ExecuteAsync("ALTER TABLE email_outbox_recipients RENAME TO unavailable_recipients");
        Assert.StartsWith("451 ", await wire.CommandAsync("."));
        await world.Lab.Mail.ExecuteAsync("ALTER TABLE unavailable_recipients RENAME TO email_outbox_recipients");
        Assert.Equal(0L, await world.QueuedAsync());
    }

    [Fact]
    public async Task A_client_that_does_not_sign_in_in_time_is_sent_away_however_busy_it_looks()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Submission:LoginTimeoutSeconds", "2"));
        await using var wire = await world.SecuredAsync(host);
        var watch = Stopwatch.StartNew();

        var reply = "";
        while (watch.Elapsed < TimeSpan.FromSeconds(8) && (reply = await wire.CommandAsync("NOOP")).StartsWith("250 "))
            await Task.Delay(300);

        Assert.StartsWith("421 4.4.2 ", reply);
    }

    [Fact]
    public async Task A_host_that_stops_tells_its_clients_on_both_ports()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var startTls = await world.SignedInAsync(host);
        await using var implicitTls = await RawAsync(host, implicitTls: true);
        await implicitTls.SecureAsync(world.Root, HostName);
        Assert.StartsWith("220 ", await implicitTls.ReplyAsync());

        var stopped = host.Services.GetRequiredService<SubmissionListeners>().StopAsync(CancellationToken.None);

        Assert.StartsWith("421 4.3.2 ", await startTls.ReplyAsync());
        Assert.StartsWith("421 4.3.2 ", await implicitTls.ReplyAsync());
        await stopped;
    }

    [Fact]
    public async Task The_MX_listener_never_offers_sign_in()
    {
        await using var server = await SmtpServer.StartAsync(tls: true);
        await using var wire = await server.GreetedAsync();
        Assert.StartsWith("220 ", await wire.CommandAsync("STARTTLS"));
        await wire.SecureAsync(server.Root);

        Assert.DoesNotContain("AUTH", await wire.CommandAsync("EHLO client.example"));
        Assert.StartsWith("502 5.5.1 ", await wire.CommandAsync("AUTH PLAIN AGZvbwBiYXI="));
        Assert.StartsWith("555 5.5.4 ", await wire.CommandAsync("MAIL FROM:<a@example.org> AUTH=<>"));
    }
}
