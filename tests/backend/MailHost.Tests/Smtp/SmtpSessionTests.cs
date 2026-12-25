using System.Diagnostics;
using Rystem.CommunicationServices.Domains.Mail.Smtp;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Smtp;

public sealed class SmtpSessionTests
{
    private const string Data = "354 ";

    private static async Task<Wire> ReadyForDataAsync(SmtpServer server)
    {
        var wire = await server.GreetedAsync();
        Assert.StartsWith("250 ", await wire.CommandAsync("MAIL FROM:<>"));
        Assert.StartsWith("250 ", await wire.CommandAsync("RCPT TO:<a@mail.test>"));
        Assert.StartsWith(Data, await wire.CommandAsync("DATA"));
        return wire;
    }

    [Fact]
    public async Task The_greeting_names_the_host_and_EHLO_lists_the_extensions()
    {
        await using var server = await SmtpServer.StartAsync();
        await using var wire = await server.ConnectAsync();
        Assert.Equal("220 mx.platform.test ESMTP", await wire.ReplyAsync());
        Assert.Equal("250-mx.platform.test\n250-SIZE 100000\n250-PIPELINING\n250-8BITMIME\n250 ENHANCEDSTATUSCODES",
            await wire.CommandAsync("EHLO client.example"));
        Assert.Equal("250 mx.platform.test", await wire.CommandAsync("HELO client.example"));
        Assert.Equal("252 2.5.2 Cannot verify", await wire.CommandAsync("VRFY someone"));
        Assert.StartsWith("214 2.0.0 ", await wire.CommandAsync("HELP"));
        Assert.StartsWith("250 2.0.0 ", await wire.CommandAsync("NOOP"));
        Assert.StartsWith("502 5.5.1 ", await wire.CommandAsync("EXPN list"));
        Assert.StartsWith("502 5.5.1 ", await wire.CommandAsync("AUTH PLAIN AGZvbwBiYXI="));
        Assert.StartsWith("502 5.5.1 ", await wire.CommandAsync("STARTTLS"));
        Assert.StartsWith("221 2.0.0 ", await wire.CommandAsync("QUIT"));
        await wire.ClosedAsync();
    }

    [Fact]
    public async Task Commands_are_accepted_only_in_their_order()
    {
        await using var server = await SmtpServer.StartAsync();
        await using var wire = await server.ConnectAsync();
        await wire.ReplyAsync();
        Assert.StartsWith("503 5.5.1 ", await wire.CommandAsync("MAIL FROM:<>"));
        await wire.CommandAsync("EHLO client.example");
        Assert.StartsWith("503 5.5.1 ", await wire.CommandAsync("RCPT TO:<a@mail.test>"));
        Assert.StartsWith("503 5.5.1 ", await wire.CommandAsync("DATA"));
        Assert.StartsWith("250 2.1.0 ", await wire.CommandAsync("MAIL FROM:<>"));
        Assert.StartsWith("503 5.5.1 ", await wire.CommandAsync("MAIL FROM:<>"));
        Assert.StartsWith("554 5.5.1 ", await wire.CommandAsync("DATA"));
        Assert.StartsWith("250 2.0.0 ", await wire.CommandAsync("RSET"));
        Assert.StartsWith("503 5.5.1 ", await wire.CommandAsync("RCPT TO:<a@mail.test>"));
        Assert.Empty(server.Handler.Messages);
    }

    [Fact]
    public async Task The_message_reaches_the_handler_unchanged_and_its_answer_is_the_reply()
    {
        await using var server = await SmtpServer.StartAsync();
        server.Handler.Data = _ => Task.FromResult(new SmtpReply(250, "2.6.0", "Taken"));
        await using var wire = await server.GreetedAsync();
        await wire.CommandAsync("MAIL FROM:<sender@remote.test> SIZE=40 BODY=8BITMIME");
        await wire.CommandAsync("RCPT TO:<a@mail.test>");
        await wire.CommandAsync("DATA");
        await wire.SendAsync("Subject: x\r\n\r\n..dot\r\n8bit \u00e8\r\n.\r\n");
        Assert.Equal("250 2.6.0 Taken", await wire.ReplyAsync());
        Assert.Equal("Subject: x\r\n\r\n.dot\r\n8bit \u00e8\r\n", server.Handler.Text);
        var envelope = Assert.Single(server.Handler.Envelopes);
        Assert.Equal(("sender@remote.test", "client.example", "127.0.0.1", false),
            (envelope.Sender, envelope.ClientName, envelope.ClientAddress.ToString(), envelope.Secured));
        Assert.Equal(["a@mail.test"], server.Handler.Recipients);
        // The next transaction starts clean.
        Assert.StartsWith("503 ", await wire.CommandAsync("DATA"));
        Assert.StartsWith("250 2.1.0 ", await wire.CommandAsync("MAIL FROM:<>"));
    }

    [Fact]
    public async Task A_pipelined_group_is_answered_in_order()
    {
        await using var server = await SmtpServer.StartAsync();
        await using var wire = await server.GreetedAsync();
        await wire.SendAsync("MAIL FROM:<>\r\nRCPT TO:<a@mail.test>\r\nDATA\r\n");
        Assert.StartsWith("250 2.1.0 ", await wire.ReplyAsync());
        Assert.StartsWith("250 2.1.5 ", await wire.ReplyAsync());
        Assert.StartsWith(Data, await wire.ReplyAsync());
        await wire.SendAsync("x\r\n.\r\nQUIT\r\n");
        Assert.StartsWith("250 2.0.0 ", await wire.ReplyAsync());
        Assert.StartsWith("221 ", await wire.ReplyAsync());
    }

    [Theory]
    [InlineData("x\r\n.\r\n")]
    [InlineData("MAIL FROM:<>\r\n")]
    public async Task Bytes_sent_before_the_go_ahead_close_the_connection_and_are_never_read(string early)
    {
        await using var server = await SmtpServer.StartAsync();
        await using var wire = await server.GreetedAsync();
        await wire.CommandAsync("MAIL FROM:<>");
        await wire.CommandAsync("RCPT TO:<a@mail.test>");
        await wire.SendAsync("DATA\r\n" + early);
        Assert.StartsWith("554 5.5.1 ", await wire.ReplyAsync());
        await wire.ClosedAsync();
        Assert.Empty(server.Handler.Messages);
        Assert.Single(server.Handler.Envelopes);
    }

    [Fact]
    public async Task A_client_that_talks_before_the_greeting_is_refused()
    {
        await using var server = await SmtpServer.StartAsync(SmtpServer.Profile with { GreetingDelay = TimeSpan.FromSeconds(1) });
        await using var wire = await server.ConnectAsync();
        await wire.SendAsync("EHLO client.example\r\nMAIL FROM:<>\r\n");
        Assert.StartsWith("554 5.5.1 ", await wire.ReplyAsync());
        await wire.ClosedAsync();
        Assert.Empty(server.Handler.Envelopes);
    }

    [Fact]
    public async Task BDAT_ends_the_connection_before_any_chunk_is_read()
    {
        await using var server = await SmtpServer.StartAsync();
        await using var wire = await server.GreetedAsync();
        await wire.CommandAsync("MAIL FROM:<>");
        await wire.CommandAsync("RCPT TO:<a@mail.test>");
        await wire.SendAsync("BDAT 14 LAST\r\nRSET\r\nMAIL FROM:<>\r\n");
        Assert.StartsWith("502 5.5.1 ", await wire.ReplyAsync());
        await wire.ClosedAsync();
        Assert.Single(server.Handler.Envelopes);
    }

    [Theory]
    [InlineData("NOOP\nMAIL FROM:<>\r\n")]
    [InlineData("NOOP\rMAIL FROM:<>\r\n")]
    [InlineData("NOOP\0\r\nMAIL FROM:<>\r\n")]
    public async Task A_bare_line_break_in_a_command_closes_the_connection(string input)
    {
        await using var server = await SmtpServer.StartAsync();
        await using var wire = await server.GreetedAsync();
        await wire.SendAsync(input);
        Assert.StartsWith("500 5.5.2 ", await wire.ReplyAsync());
        await wire.ClosedAsync();
        Assert.Empty(server.Handler.Envelopes);
    }

    [Theory]
    [InlineData("\n.\n")]
    [InlineData("\n.\r\n")]
    [InlineData("\r\n.\n")]
    [InlineData("\r.\r")]
    [InlineData("\r\n\0.\r\n")]
    public async Task A_smuggled_terminator_closes_the_connection_and_delivers_nothing(string terminator)
    {
        await using var server = await SmtpServer.StartAsync();
        await using var wire = await ReadyForDataAsync(server);
        await wire.SendAsync("Subject: first\r\n\r\nbody" + terminator +
            "MAIL FROM:<forged@other.test>\r\nRCPT TO:<a@mail.test>\r\nDATA\r\nsecond\r\n.\r\n");
        Assert.StartsWith("554 5.6.0 ", await wire.ReplyAsync());
        await wire.ClosedAsync();
        Assert.Empty(server.Handler.Messages);
        Assert.Single(server.Handler.Envelopes);
    }

    [Fact]
    public async Task A_declared_or_actual_size_over_the_limit_is_refused_and_the_session_goes_on()
    {
        await using var server = await SmtpServer.StartAsync(SmtpServer.Profile with { MaximumMessageBytes = 100 });
        await using var wire = await server.GreetedAsync();
        Assert.StartsWith("552 5.3.4 ", await wire.CommandAsync("MAIL FROM:<> SIZE=101"));
        await wire.CommandAsync("MAIL FROM:<> SIZE=100");
        await wire.CommandAsync("RCPT TO:<a@mail.test>");
        await wire.CommandAsync("DATA");
        await wire.SendAsync(new string('a', 99) + "\r\n.\r\n");
        Assert.StartsWith("552 5.3.4 ", await wire.ReplyAsync());
        await wire.CommandAsync("MAIL FROM:<>");
        await wire.CommandAsync("RCPT TO:<a@mail.test>");
        await wire.CommandAsync("DATA");
        await wire.SendAsync(new string('a', 999) + "\r\n.\r\n");
        Assert.StartsWith("552 5.3.4 ", await wire.ReplyAsync());
        Assert.StartsWith("250 ", await wire.CommandAsync("NOOP"));
        Assert.Empty(server.Handler.Messages);
    }

    [Fact]
    public async Task A_message_far_over_the_limit_ends_the_connection_without_being_read_to_its_end()
    {
        await using var server = await SmtpServer.StartAsync(SmtpServer.Profile with { MaximumMessageBytes = 100 });
        await using var wire = await ReadyForDataAsync(server);
        await wire.SendAsync(string.Concat(Enumerable.Repeat(new string('a', 100) + "\r\n", 800)));
        Assert.StartsWith("552 5.3.4 ", await wire.ReplyAsync());
        await wire.ClosedAsync();
        Assert.Empty(server.Handler.Messages);
    }

    [Theory]
    [InlineData(999, "500 5.5.2 ")]
    public async Task An_overlong_text_line_is_refused_after_the_message(int length, string reply)
    {
        await using var server = await SmtpServer.StartAsync();
        await using var wire = await ReadyForDataAsync(server);
        await wire.SendAsync(new string('a', length) + "\r\n.\r\n");
        Assert.StartsWith(reply, await wire.ReplyAsync());
        Assert.Empty(server.Handler.Messages);
    }

    [Fact]
    public async Task A_command_line_over_the_limit_ends_the_connection()
    {
        await using var server = await SmtpServer.StartAsync();
        await using var wire = await server.GreetedAsync();
        await wire.SendAsync("NOOP " + new string('a', 2000));
        Assert.StartsWith("500 5.5.6 ", await wire.ReplyAsync());
        await wire.ClosedAsync();
    }

    [Fact]
    public async Task Recipients_beyond_the_limit_of_a_transaction_are_asked_to_come_back()
    {
        await using var server = await SmtpServer.StartAsync();
        await using var wire = await server.GreetedAsync();
        await wire.CommandAsync("MAIL FROM:<>");
        Assert.StartsWith("550 5.1.1 ", await wire.CommandAsync("RCPT TO:<unknown@mail.test>"));
        Assert.StartsWith("250 ", await wire.CommandAsync("RCPT TO:<a@mail.test>"));
        Assert.StartsWith("452 4.5.3 ", await wire.CommandAsync("RCPT TO:<b@mail.test>"));
        Assert.Equal(["unknown@mail.test", "a@mail.test"], server.Handler.Recipients);
    }

    [Fact]
    public async Task Refused_recipients_are_answered_slowly_and_then_the_connection_is_closed()
    {
        await using var server = await SmtpServer.StartAsync(SmtpServer.Profile with
        {
            UnknownRecipientsBeforeDelay = 2, MaximumUnknownRecipients = 4, UnknownRecipientDelay = TimeSpan.FromMilliseconds(300)
        });
        await using var wire = await server.GreetedAsync();
        await wire.CommandAsync("MAIL FROM:<>");
        await wire.CommandAsync("RCPT TO:<unknown1@mail.test>");
        await wire.CommandAsync("RCPT TO:<unknown2@mail.test>");
        var clock = Stopwatch.StartNew();
        Assert.StartsWith("550 ", await wire.CommandAsync("RCPT TO:<unknown3@mail.test>"));
        Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(250));
        Assert.StartsWith("421 4.7.0 ", await wire.CommandAsync("RCPT TO:<unknown4@mail.test>"));
        await wire.ClosedAsync();
    }

    [Fact]
    public async Task Too_many_protocol_errors_end_the_session()
    {
        await using var server = await SmtpServer.StartAsync(SmtpServer.Profile with { MaximumErrors = 3 });
        await using var wire = await server.GreetedAsync();
        Assert.StartsWith("500 ", await wire.CommandAsync("BOGUS"));
        Assert.StartsWith("501 ", await wire.CommandAsync("DATA now"));
        Assert.StartsWith("503 ", await wire.CommandAsync("DATA"));
        Assert.StartsWith("421 4.7.0 ", await wire.ReplyAsync());
        await wire.ClosedAsync();
    }

    [Fact]
    public async Task A_session_holds_a_bounded_number_of_transactions()
    {
        await using var server = await SmtpServer.StartAsync(SmtpServer.Profile with { MaximumTransactions = 2 });
        await using var wire = await server.GreetedAsync();
        for (var i = 0; i < 2; i++)
        {
            Assert.StartsWith("250 ", await wire.CommandAsync("MAIL FROM:<>"));
            await wire.CommandAsync("RSET");
        }
        Assert.StartsWith("421 4.7.0 ", await wire.CommandAsync("MAIL FROM:<>"));
        await wire.ClosedAsync();
    }

    [Fact]
    public async Task An_idle_client_is_given_up()
    {
        await using var server = await SmtpServer.StartAsync(SmtpServer.Profile with { CommandTimeout = TimeSpan.FromMilliseconds(500) });
        await using var wire = await server.ConnectAsync();
        await wire.ReplyAsync();
        Assert.StartsWith("421 4.4.2 ", await wire.ReplyAsync());
        await wire.ClosedAsync();
    }

    [Fact]
    public async Task A_client_that_stops_during_the_data_is_given_up()
    {
        await using var server = await SmtpServer.StartAsync(SmtpServer.Profile with { DataTimeout = TimeSpan.FromMilliseconds(500) });
        await using var wire = await ReadyForDataAsync(server);
        await wire.SendAsync("half a message\r\n");
        Assert.StartsWith("421 4.4.2 ", await wire.ReplyAsync());
        await wire.ClosedAsync();
        Assert.Empty(server.Handler.Messages);
    }

    [Fact]
    public async Task The_data_as_a_whole_has_a_deadline_however_steadily_it_trickles()
    {
        await using var server = await SmtpServer.StartAsync(SmtpServer.Profile with { DataDeadline = TimeSpan.FromSeconds(1) });
        await using var wire = await ReadyForDataAsync(server);
        var reply = wire.ReplyAsync();
        var clock = Stopwatch.StartNew();
        while (!reply.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(8))
        {
            try { await wire.SendAsync("x\r\n"); }
            catch (IOException) { break; }
            await Task.Delay(100);
        }
        Assert.StartsWith("421 4.4.2 ", await reply);
        Assert.Empty(server.Handler.Messages);
    }

    [Fact]
    public async Task Commands_that_move_nothing_are_counted_until_a_message_arrives()
    {
        await using var server = await SmtpServer.StartAsync(SmtpServer.Profile with { MaximumIdleCommands = 4 });
        await using var wire = await server.GreetedAsync();
        for (var i = 0; i < 2; i++)
        {
            foreach (var command in new[] { "NOOP", "RSET" }) Assert.StartsWith("250 ", await wire.CommandAsync(command));
            await wire.CommandAsync("MAIL FROM:<>");
            await wire.CommandAsync("RCPT TO:<a@mail.test>");
            await wire.CommandAsync("DATA");
            await wire.SendAsync("x\r\n.\r\n");
            Assert.StartsWith("250 ", await wire.ReplyAsync());
        }
        foreach (var command in new[] { "NOOP", "RSET", "EHLO client.example", "VRFY x" })
            Assert.StartsWith("2", await wire.CommandAsync(command));
        Assert.StartsWith("421 4.7.0 ", await wire.CommandAsync("NOOP"));
        await wire.ClosedAsync();
    }

    [Fact]
    public async Task A_session_has_a_lifetime_however_busy_it_is()
    {
        await using var server = await SmtpServer.StartAsync(SmtpServer.Profile with { SessionLifetime = TimeSpan.FromSeconds(1) });
        await using var wire = await server.GreetedAsync();
        var clock = Stopwatch.StartNew();
        string reply;
        do
        {
            await Task.Delay(100);
            reply = await wire.CommandAsync("NOOP");
        } while (reply.StartsWith("250 ", StringComparison.Ordinal) && clock.Elapsed < TimeSpan.FromSeconds(8));
        Assert.StartsWith("421 4.4.2 ", reply);
    }

    [Fact]
    public async Task A_handler_that_fails_is_never_reported_as_success()
    {
        await using var server = await SmtpServer.StartAsync();
        server.Handler.Data = _ => throw new InvalidOperationException("database is down");
        await using var wire = await ReadyForDataAsync(server);
        await wire.SendAsync("x\r\n.\r\n");
        Assert.StartsWith("451 4.3.0 ", await wire.ReplyAsync());
        server.Handler.Recipient = _ => throw new InvalidOperationException("database is down");
        await wire.CommandAsync("MAIL FROM:<>");
        Assert.StartsWith("451 4.3.0 ", await wire.CommandAsync("RCPT TO:<a@mail.test>"));
    }

    [Fact]
    public async Task Nothing_is_answered_before_the_handler_is_done()
    {
        await using var server = await SmtpServer.StartAsync();
        var commit = new TaskCompletionSource<SmtpReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Handler.Data = _ => commit.Task;
        await using var wire = await ReadyForDataAsync(server);
        await wire.SendAsync("x\r\n.\r\n");
        var reply = wire.ReplyAsync();
        await Task.Delay(300);
        Assert.False(reply.IsCompleted);
        commit.SetResult(new(250, "2.0.0", "Committed"));
        Assert.Equal("250 2.0.0 Committed", await reply);
    }

    [Fact]
    public async Task Shutdown_tells_idle_clients_and_lets_a_message_in_progress_finish()
    {
        await using var server = await SmtpServer.StartAsync();
        await using var idle = await server.GreetedAsync();
        await using var busy = await ReadyForDataAsync(server);
        var stopping = server.Listener.StopAsync(CancellationToken.None);
        Assert.StartsWith("421 4.3.2 ", await idle.ReplyAsync());
        await busy.SendAsync("x\r\n.\r\n");
        Assert.StartsWith("250 ", await busy.ReplyAsync());
        Assert.StartsWith("421 4.3.2 ", await busy.ReplyAsync());
        await stopping.WaitAsync(Wire.Patience);
        Assert.False(server.Listener.Accepting);
        await Assert.ThrowsAnyAsync<Exception>(() => server.ConnectAsync());
    }

    [Fact]
    public async Task Shutdown_cuts_a_client_off_when_the_drain_time_is_over()
    {
        await using var server = await SmtpServer.StartAsync(drain: TimeSpan.FromMilliseconds(500));
        await using var busy = await ReadyForDataAsync(server);
        await server.Listener.StopAsync(CancellationToken.None).WaitAsync(Wire.Patience);
        await busy.ClosedAsync();
        Assert.Empty(server.Handler.Messages);
    }
}
