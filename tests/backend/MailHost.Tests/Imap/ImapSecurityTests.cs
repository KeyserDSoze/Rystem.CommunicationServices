using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Npgsql;
using Rystem.CommunicationServices.Business.Mail.Mailboxes;
using Rystem.CommunicationServices.MailHost.Tests.Smtp;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Imap;

/// <summary>What a client that means harm, or a fault at the wrong moment, may not achieve (009-AC-04, FR-019).</summary>
[Collection("DKIM signing")]
public sealed class ImapSecurityTests : ImapHostFixture
{
    private sealed class Provider(CapturedLog log) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => log;
        public void Dispose() { }
    }

    /// <summary>A clock that runs like the real one and can be moved ahead.</summary>
    private sealed class Clock : TimeProvider
    {
        private long ahead;
        private int timers;
        public int Timers => Volatile.Read(ref timers);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Increment(ref timers);
            return base.CreateTimer(callback, state, dueTime, period);
        }
        public override long GetTimestamp() => base.GetTimestamp() + Interlocked.Read(ref ahead);
        public void Advance(TimeSpan by) => Interlocked.Add(ref ahead, (long)(by.TotalSeconds * TimestampFrequency));
    }

    private const string CheckFunction = "rystem_mail_auth_check(uuid,uuid,uuid,text)";

    private static Task BreakCheckAsync(ImapWorld world) =>
        world.Lab.ExecuteAsync($"ALTER FUNCTION {CheckFunction} RENAME TO unavailable_check");

    private static Task RepairCheckAsync(ImapWorld world) =>
        world.Lab.ExecuteAsync("ALTER FUNCTION unavailable_check(uuid,uuid,uuid,text) RENAME TO rystem_mail_auth_check");

    private static Task RevokeAsync(ImapWorld world) =>
        world.Lab.ExecuteAsync("UPDATE mail_app_passwords SET revoked_at = clock_timestamp()");

    /// <summary>The next response, or what happened instead.</summary>
    private static async Task<string> NextAsync(ImapWire wire, int seconds)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        try { return await wire.ResponseAsync(deadline.Token) ?? "<closed>"; }
        catch (OperationCanceledException) { return "<still waiting>"; }
    }

    private static async Task TrickleAsync(ImapWire wire, string piece, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await wire.SendAsync(piece);
                await Task.Delay(300, stop);
            }
        }
        // The server closes on it.
        catch (Exception) { }
    }

    private static async Task<bool> EventuallyAsync(Func<Task<bool>> state, int seconds)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!await state())
        {
            if (DateTime.UtcNow > until) return false;
            await Task.Delay(50);
        }
        return true;
    }

    /// <summary>A transaction that keeps a table from the server while it is open.</summary>
    private static async Task<NpgsqlConnection> HoldAsync(ImapWorld world, string table, string mode)
    {
        var connection = await world.Lab.Owner.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"BEGIN; LOCK TABLE {table} IN {mode} MODE", connection);
        await command.ExecuteNonQueryAsync();
        return connection;
    }

    private static async Task ReleaseAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand("ROLLBACK", connection);
        await command.ExecuteNonQueryAsync();
    }

    private static Task<long> WaitingForLocksAsync(ImapWorld world) => world.Lab.ScalarAsync<long>($"""
        SELECT count(*) FROM pg_locks l JOIN pg_stat_activity a USING (pid)
        WHERE NOT l.granted AND a.usename = '{new NpgsqlConnectionStringBuilder(world.AccessRole).Username}'
        """);

    [Theory]
    [InlineData("{1000}")]
    [InlineData("{1000+}")]
    public async Task A_literal_before_signing_in_must_arrive_within_the_time_allowed_to_sign_in(string literal)
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Imap:LoginTimeoutSeconds", "3"));
        await using var wire = await world.WireAsync(host);
        await wire.SendAsync($"a LOGIN {literal}\r\n");
        if (!literal.Contains('+')) Assert.StartsWith("+ ", await wire.ResponseAsync());
        using var stop = new CancellationTokenSource();
        var trickle = TrickleAsync(wire, "x", stop.Token);

        var response = await NextAsync(wire, 15);

        await stop.CancelAsync();
        await trickle;
        Assert.StartsWith("* BYE ", response);
    }

    [Theory]
    [InlineData("CREATE {2000}")]
    [InlineData("APPEND INBOX {2000}")]
    public async Task A_literal_after_signing_in_has_one_deadline_for_its_whole_length(string command)
    {
        await using var world = await WorldAsync();
        // Two seconds and then two more for 2000 octets; each piece arrives well within the time for one read.
        await using var host = world.Start(("Imap:TransferTimeoutSeconds", "2"), ("Imap:MinimumTransferBytesPerSecond", "1000"));
        await using var wire = await world.SignedInAsync(host);
        await wire.SendAsync($"a {command}\r\n");
        Assert.StartsWith("+ ", await wire.ResponseAsync());
        using var stop = new CancellationTokenSource();
        var trickle = TrickleAsync(wire, "x", stop.Token);

        var response = await NextAsync(wire, 20);

        await stop.CancelAsync();
        await trickle;
        Assert.StartsWith("* BYE ", response);
    }

    [Fact]
    public async Task A_literal_that_keeps_the_minimum_rate_may_take_longer_than_one_read()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Imap:TransferTimeoutSeconds", "1"), ("Imap:MinimumTransferBytesPerSecond", "200"));
        await using var wire = await world.SignedInAsync(host);
        await wire.SendAsync("a APPEND INBOX {2000}\r\n");
        Assert.StartsWith("+ ", await wire.ResponseAsync());
        for (var i = 0; i < 4; i++)
        {
            await Task.Delay(500);
            await wire.SendAsync(new string('y', 500));
        }
        await wire.SendAsync("\r\n");
        Assert.StartsWith("a OK ", (await wire.UntilAsync("a"))[^1]);
    }

    [Fact]
    public async Task Commands_in_a_row_do_not_extend_the_time_to_sign_in()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Imap:LoginTimeoutSeconds", "1"));
        await using var wire = await world.WireAsync(host);
        const int commands = 200_000;
        var writing = Task.Run(async () =>
        {
            var batch = string.Concat(Enumerable.Repeat("a NOOP\r\n", 1000));
            try
            {
                for (var i = 0; i < commands / 1000; i++) await wire.SendAsync(batch);
            }
            catch (Exception) { }
        });
        var answered = 0;
        var last = "";
        while (await NextAsync(wire, 30) is var response && !response.StartsWith('<'))
        {
            last = response;
            if (response.StartsWith("a OK", StringComparison.Ordinal)) answered++;
            if (answered == commands) break;
        }
        await wire.DisposeAsync();
        await writing;
        Assert.True(answered < commands, "Every command was answered long after the time to sign in had passed.");
        Assert.StartsWith("* BYE ", last);
    }

    [Theory]
    [InlineData("a NOOP\0 {8+}\r\nb NOOP\r\n\r\n", false)]
    [InlineData("a X\n {8+}\r\nb NOOP\r\n\r\n", false)]
    [InlineData("a X {8+}\nb NOOP\r\n\r\n", false)]
    [InlineData("a NOOP\0 {8+}\r\nb NOOP\r\n\r\n", true)]
    public async Task A_rejected_line_that_announces_octets_closes_the_connection(string input, bool signedIn)
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = signedIn ? await world.SignedInAsync(host) : await world.WireAsync(host);
        await wire.SendAsync(input);
        Assert.StartsWith("* BYE ", await NextAsync(wire, 10));
        Assert.Equal("<closed>", await NextAsync(wire, 10));
    }

    [Fact]
    public async Task A_revoked_session_stops_receiving_a_running_FETCH()
    {
        const int messages = 60;
        await using var world = await WorldAsync();
        await using var host = world.Start(("Imap:RevalidateSeconds", "1"));
        var store = await world.StoreAsync();
        var inbox = await world.FolderAsync("INBOX");
        var raw = System.Text.Encoding.ASCII.GetBytes("Subject: big\r\n\r\n" + new string('z', 400_000) + "\r\n");
        for (var i = 0; i < messages; i++)
            await store.AppendAsync(world.Context, inbox, new(new MemoryStream(raw), 0, [], DateTimeOffset.UtcNow), CancellationToken.None);
        await using var wire = await world.SignedInAsync(host);
        await wire.RunAsync("SELECT INBOX");
        await wire.SendAsync("a FETCH 1:* BODY.PEEK[]\r\n");
        Assert.StartsWith("* 1 FETCH", await NextAsync(wire, 10));

        await RevokeAsync(world);
        // The client reads nothing for a while: the server is held in the middle of its answer.
        await Task.Delay(3000);

        var received = 1;
        string response;
        while (!(response = await NextAsync(wire, 20)).StartsWith('<') && !response.StartsWith("a ", StringComparison.Ordinal))
            if (response.Contains(" FETCH (", StringComparison.Ordinal)) received++;
        Assert.Equal("<closed>", response);
        Assert.InRange(received, 1, messages - 1);
    }

    [Theory]
    [InlineData("SEARCH BODY lunch", "mail_search_text", "ACCESS EXCLUSIVE")]
    [InlineData("STORE 1 +FLAGS (\\Flagged)", "mail_entries", "EXCLUSIVE")]
    [InlineData("COPY 1 Archive", "mail_entries", "EXCLUSIVE")]
    public async Task A_revoked_session_is_ended_while_a_command_still_runs(string command, string table, string mode)
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Imap:RevalidateSeconds", "1"));
        await world.DeliverAsync();
        await using var wire = await world.SignedInAsync(host);
        await wire.RunAsync("SELECT INBOX");
        await using var held = await HoldAsync(world, table, mode);
        await wire.SendAsync($"a {command}\r\n");
        Assert.True(await EventuallyAsync(async () => await WaitingForLocksAsync(world) > 0, 10));

        await RevokeAsync(world);

        var response = await NextAsync(wire, 10);
        await ReleaseAsync(held);
        Assert.StartsWith("* BYE ", response);
    }

    [Fact]
    public async Task An_idle_that_is_notified_all_the_time_is_still_checked()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Imap:RevalidateSeconds", "1"), ("Imap:IdlePollSeconds", "30"));
        await using var wire = await world.SignedInAsync(host);
        await wire.RunAsync("SELECT INBOX");
        Assert.StartsWith("+ ", (await wire.CommandAsync("i", "IDLE"))[^1]);
        using var stop = new CancellationTokenSource();
        var noise = Enumerable.Range(0, 4).Select(async writer =>
        {
            for (var i = 0; !stop.IsCancellationRequested; i++)
                await world.Lab.ExecuteAsync($"SELECT pg_notify('rystem_mail', '{world.Mailbox}:{writer}.{i}')");
        }).ToArray();
        await Task.Delay(500);

        await RevokeAsync(world);

        var response = await NextAsync(wire, 10);
        await stop.CancelAsync();
        await Task.WhenAll(noise);
        Assert.StartsWith("* BYE ", response);
    }

    [Fact]
    public async Task Checks_that_fail_refuse_commands_and_end_the_session_only_after_a_minute()
    {
        var clock = new Clock();
        await using var world = await WorldAsync();
        await using var host = world.Start(clock, new Provider(new CapturedLog()));
        await using var wire = await world.SignedInAsync(host);
        async Task<string> NoopAsync(TimeSpan later)
        {
            clock.Advance(later);
            await wire.SendAsync("a NOOP\r\n");
            return await NextAsync(wire, 10);
        }

        await BreakCheckAsync(world);
        Assert.StartsWith("a NO [UNAVAILABLE]", await NoopAsync(TimeSpan.FromSeconds(31)));
        Assert.StartsWith("a NO [UNAVAILABLE]", await NoopAsync(TimeSpan.FromSeconds(20)));
        await RepairCheckAsync(world);
        Assert.StartsWith("a OK", await NoopAsync(TimeSpan.FromSeconds(6)));
        // The minute counts from the last check that succeeded.
        await BreakCheckAsync(world);
        Assert.StartsWith("a NO [UNAVAILABLE]", await NoopAsync(TimeSpan.FromSeconds(31)));
        Assert.StartsWith("* BYE ", await NoopAsync(TimeSpan.FromSeconds(31)));
    }

    [Fact]
    public async Task A_check_that_keeps_failing_is_repeated_only_now_and_then()
    {
        var log = new CapturedLog();
        await using var world = await WorldAsync();
        await using var host = world.Start(new Provider(log), ("Imap:RevalidateSeconds", "1"));
        await using var wire = await world.SignedInAsync(host);
        await BreakCheckAsync(world);

        await Task.Delay(4000);

        var checks = log.Lines.Count(x => x.Contains("could not be checked", StringComparison.Ordinal));
        Assert.InRange(checks, 1, 5);
        Assert.StartsWith("a NO [UNAVAILABLE]", (await wire.CommandAsync("a", "NOOP"))[^1]);
    }

    [Fact]
    public async Task An_idle_that_cannot_be_checked_waits_instead_of_spinning_on_notifications()
    {
        var clock = new Clock();
        var log = new CapturedLog();
        await using var world = await WorldAsync();
        await using var host = world.Start(clock, new Provider(log), ("Imap:RevalidateSeconds", "1"));
        await using var wire = await world.SignedInAsync(host);
        await wire.RunAsync("SELECT INBOX");
        Assert.StartsWith("+ ", (await wire.CommandAsync("i", "IDLE"))[^1]);
        await BreakCheckAsync(world);
        Assert.True(await EventuallyAsync(() => Task.FromResult(log.Lines.Any(x => x.Contains("could not be checked",
            StringComparison.Ordinal))), 10));

        await world.Lab.ExecuteAsync($"SELECT pg_notify('rystem_mail', '{world.Mailbox}:1')");
        var before = clock.Timers;
        await Task.Delay(2000);

        Assert.InRange(clock.Timers - before, 0, 50);
    }

    [Fact]
    public async Task A_search_looks_for_only_so_many_texts()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await world.DeliverAsync();
        await using var wire = await world.SignedInAsync(host);
        await wire.RunAsync("SELECT INBOX");
        string Keys(int count, Func<int, string> key) => string.Join(' ', Enumerable.Range(0, count).Select(key));

        Assert.Contains(" OK SEARCH", await wire.RunAsync("SEARCH " + Keys(10, i => "NOT BODY w" + i)));
        Assert.Contains(" OK SEARCH", await wire.RunAsync("SEARCH " + Keys(50, _ => "BODY body")));
        Assert.Contains(" NO [LIMIT]", await wire.RunAsync("SEARCH " + Keys(11, i => (i % 2 == 0 ? "BODY w" : "TEXT w") + i)));
    }

    [Fact]
    public async Task A_search_that_takes_too_long_is_given_up_and_the_session_goes_on()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Imap:SearchTimeoutSeconds", "1"));
        await world.DeliverAsync();
        await using var wire = await world.SignedInAsync(host);
        await wire.RunAsync("SELECT INBOX");
        await using var held = await HoldAsync(world, "mail_search_text", "ACCESS EXCLUSIVE");
        await wire.SendAsync("a SEARCH BODY lunch\r\n");

        var response = await NextAsync(wire, 10);

        await ReleaseAsync(held);
        Assert.StartsWith("a NO [LIMIT]", response);
        Assert.StartsWith("b OK", (await wire.CommandAsync("b", "NOOP"))[^1]);
    }

    [Fact]
    public async Task A_search_stops_when_its_client_goes_away()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Imap:SearchTimeoutSeconds", "300"));
        await world.DeliverAsync();
        var wire = await world.SignedInAsync(host);
        await wire.RunAsync("SELECT INBOX");
        await using var held = await HoldAsync(world, "mail_search_text", "ACCESS EXCLUSIVE");
        await wire.SendAsync("a SEARCH BODY lunch\r\n");
        Assert.True(await EventuallyAsync(async () => await WaitingForLocksAsync(world) > 0, 10));

        await wire.DisposeAsync();

        var stopped = await EventuallyAsync(async () => await WaitingForLocksAsync(world) == 0, 10);
        await ReleaseAsync(held);
        Assert.True(stopped, "The search went on for a client that had left.");
    }

    [Fact]
    public async Task Shared_mailboxes_whose_address_holds_delimiters_and_wildcards_can_be_opened()
    {
        await using var world = await WorldAsync();
        var (_, clerk) = await world.SharedAsync(rights: 1, address: "a/b*c@mail.test");
        await world.DeliverAsync("For everyone", context: clerk);
        await using var host = world.Start();
        using var client = await world.ClientAsync(host);

        var folders = await client.GetFoldersAsync(client.SharedNamespaces[0]);
        Assert.Contains(folders, x => x.FullName == "Shared/a!2fb!2ac@mail.test/INBOX");
        var folder = await client.GetFolderAsync("Shared/a!2fb!2ac@mail.test/INBOX");
        await folder.OpenAsync(MailKit.FolderAccess.ReadOnly);
        Assert.Equal("For everyone", (await folder.GetMessageAsync(0)).Subject);

        await using var wire = await world.SignedInAsync(host);
        var list = await wire.RunAsync("LIST \"\" Shared/%");
        Assert.Contains("\"Shared/a!2fb!2ac@mail.test\"", list);
        Assert.DoesNotContain("a/b", await wire.RunAsync("LIST \"\" *"));
        Assert.Contains("\"Shared/a!2fb!2ac@mail.test\"", await wire.RunAsync("GETQUOTAROOT Shared/a!2fb!2ac@mail.test/INBOX"));
    }
}
