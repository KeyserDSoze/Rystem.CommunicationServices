// MailKit marks most of what a test reads as possibly null; a null would fail the assertion anyway.
#nullable disable warnings
using MailKit;
using Npgsql;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Imap;

/// <summary>IDLE: what another session, process or node does arrives while a client waits (009-AC-05, FR-016).</summary>
[Collection("DKIM signing")]
public sealed class ImapIdleTests : ImapHostFixture
{
    // Longer than the wait of any test here, so that only a notification can be what arrives.
    private static readonly (string, string?) NotificationOnly = ("Imap:IdlePollSeconds", "30");

    private static async Task<List<string>> IdleAsync(ImapWire wire)
    {
        Assert.StartsWith("+ ", (await wire.CommandAsync("i", "IDLE"))[^1]);
        return [];
    }

    private static async Task DoneAsync(ImapWire wire)
    {
        await wire.SendAsync("DONE\r\n");
        Assert.StartsWith("i OK ", (await wire.UntilAsync("i"))[^1]);
    }

    private static async Task<string> NextAsync(ImapWire wire)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await wire.ResponseAsync(deadline.Token);
    }

    [Fact]
    public async Task MailKit_is_told_of_mail_delivered_by_another_process()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(NotificationOnly);
        using var client = await world.ClientAsync(host);
        await client.Inbox.OpenAsync(FolderAccess.ReadWrite);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Inbox.CountChanged += (_, _) => arrived.TrySetResult();
        using var done = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var idle = client.IdleAsync(done.Token);

        await world.DeliverAsync("while idle");

        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await done.CancelAsync();
        await idle;
        Assert.Equal(1, client.Inbox.Count);
        Assert.Equal("while idle", (await client.Inbox.GetMessageAsync(0)).Subject);
    }

    [Fact]
    public async Task Flags_expunges_and_appends_of_another_server_arrive()
    {
        await using var world = await WorldAsync();
        await using var first = world.Start(NotificationOnly);
        await using var second = world.Start(NotificationOnly);
        await world.DeliverAsync("one");
        await using var waiting = await world.SignedInAsync(first);
        await waiting.RunAsync("SELECT INBOX");
        await IdleAsync(waiting);
        await using var other = await world.SignedInAsync(second);
        await other.RunAsync("SELECT INBOX");

        await other.RunAsync("STORE 1 +FLAGS.SILENT (\\Flagged)");
        Assert.Equal("* 1 FETCH (FLAGS (\\Flagged \\Recent))", await NextAsync(waiting));
        await other.SendAsync("a APPEND INBOX {14+}\r\nSubject: x\r\n\r\n\r\n");
        Assert.StartsWith("a OK ", (await other.UntilAsync("a"))[^1]);
        Assert.Equal("* 2 EXISTS", await NextAsync(waiting));
        Assert.StartsWith("* ", await NextAsync(waiting));
        await other.RunAsync("STORE 1 +FLAGS.SILENT (\\Deleted)");
        Assert.Equal("* 1 FETCH (FLAGS (\\Flagged \\Deleted \\Recent))", await NextAsync(waiting));
        await other.RunAsync("EXPUNGE");
        Assert.Equal("* 1 EXPUNGE", await NextAsync(waiting));
        await DoneAsync(waiting);
    }

    [Fact]
    public async Task A_change_nobody_announced_is_found_by_looking()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(("Imap:IdlePollSeconds", "1"));
        await world.DeliverAsync("one");
        await using var wire = await world.SignedInAsync(host);
        await wire.RunAsync("SELECT INBOX");
        await IdleAsync(wire);

        // Written straight to the tables: no notification is sent.
        await world.Lab.ExecuteAsync("""
            BEGIN;
            UPDATE mail_mailboxes SET modseq = modseq + 1;
            UPDATE mail_entries e SET flags = 2, modseq = m.modseq FROM mail_mailboxes m WHERE m.id = e.mailbox_id;
            COMMIT
            """);

        Assert.Equal("* 1 FETCH (FLAGS (\\Answered \\Recent))", await NextAsync(wire));
        await DoneAsync(wire);
    }

    [Fact]
    public async Task All_sessions_share_one_listening_connection_which_comes_back_when_lost()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start(NotificationOnly);
        var user = new NpgsqlConnectionStringBuilder(world.AccessRole).Username;
        var sessions = new List<ImapWire>();
        for (var i = 0; i < 4; i++)
        {
            var wire = await world.SignedInAsync(host);
            sessions.Add(wire);
            await wire.RunAsync("SELECT INBOX");
            await IdleAsync(wire);
        }
        // With every session waiting, the listener is all that stays connected.
        var connections = $"SELECT count(*) FROM pg_stat_activity WHERE usename = '{user}'";
        await UntilAsync(async () => await world.Lab.ScalarAsync<long>(connections) == 1);
        var listener = await world.Lab.ScalarAsync<int>($"SELECT pid FROM pg_stat_activity WHERE usename = '{user}'");

        await world.Lab.ExecuteAsync($"SELECT pg_terminate_backend({listener})");
        await UntilAsync(async () => await world.Lab.ScalarAsync<long>(connections + $" AND pid <> {listener}") == 1);
        await world.DeliverAsync("after the loss");

        foreach (var wire in sessions)
        {
            Assert.Equal("* 1 EXISTS", await NextAsync(wire));
            await wire.DisposeAsync();
        }
    }

    [Fact]
    public async Task Idle_without_a_selection_ends_with_DONE_and_nothing_else()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.SignedInAsync(host);
        await IdleAsync(wire);
        await DoneAsync(wire);
        await IdleAsync(wire);
        await wire.SendAsync("a NOOP\r\n");
        Assert.StartsWith("i BAD ", (await wire.UntilAsync("i"))[^1]);
        Assert.StartsWith("b OK ", (await wire.CommandAsync("b", "NOOP"))[^1]);
    }

    private static async Task UntilAsync(Func<Task<bool>> state)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!await state()) await Task.Delay(50, deadline.Token);
    }
}
