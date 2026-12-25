using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Imap;

/// <summary>Two sessions on one folder (009-AC-06, FR-017).</summary>
[Collection("DKIM signing")]
public sealed class ImapConcurrencyTests : ImapHostFixture
{
    [Fact]
    public async Task Changes_of_others_are_told_only_when_permitted_and_numbers_stay_consistent()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        foreach (var subject in new[] { "one", "two", "three" }) await world.DeliverAsync(subject);
        await using var first = await world.SignedInAsync(host);
        await first.RunAsync("SELECT INBOX");
        await using var second = await world.SignedInAsync(host);
        await second.RunAsync("SELECT INBOX");
        await second.RunAsync("STORE 1 +FLAGS.SILENT (\\Deleted)");
        await second.RunAsync("STORE 3 +FLAGS.SILENT (\\Flagged)");
        await second.RunAsync("EXPUNGE");

        // By sequence number nothing may move.
        foreach (var command in new[] { "FETCH 1:3 FLAGS", "SEARCH ALL", "STORE 2 +FLAGS (\\Seen)", "STORE 1 +FLAGS (\\Seen)" })
        {
            var answer = await first.RunAsync(command);
            Assert.DoesNotContain("EXPUNGE\n", answer);
            Assert.Contains(" OK ", answer);
        }
        Assert.Contains("* 3 FETCH (FLAGS (\\Flagged \\Recent))", await first.RunAsync("FETCH 3 FLAGS"));
        var noop = await first.RunAsync("NOOP");
        Assert.Contains("* 1 EXPUNGE", noop);
        Assert.Equal("* 1 FETCH (FLAGS (\\Seen \\Recent) UID 2)", (await first.CommandAsync("a", "UID FETCH 2 FLAGS"))[0]);
        Assert.Equal("* SEARCH 1 2", (await first.CommandAsync("b", "SEARCH ALL"))[0]);
    }

    [Fact]
    public async Task New_messages_and_flags_of_others_arrive_at_the_next_command()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await world.DeliverAsync("one");
        await using var wire = await world.SignedInAsync(host);
        await wire.RunAsync("SELECT INBOX");

        await world.DeliverAsync("two");
        var noop = await wire.RunAsync("NOOP");
        Assert.Contains("* 2 EXISTS\n* 2 RECENT", noop);

        await world.Lab.ExecuteAsync("""
            UPDATE mail_mailboxes SET modseq = modseq + 1;
            UPDATE mail_entries e SET flags = 2, modseq = m.modseq FROM mail_mailboxes m WHERE m.id = e.mailbox_id AND e.uid = 1
            """);
        Assert.Contains("* 1 FETCH (FLAGS (\\Answered \\Recent))", await wire.RunAsync("CHECK"));
        Assert.DoesNotContain("FETCH (", await wire.RunAsync("NOOP"));
    }

    [Fact]
    public async Task A_session_sees_exactly_the_store_after_many_concurrent_changes()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        for (var i = 0; i < 10; i++) await world.DeliverAsync("seed " + i);
        await using var watcher = await world.SignedInAsync(host);
        await watcher.RunAsync("SELECT INBOX");
        var view = Enumerable.Range(1, 10).Select(x => (long)x).ToList();
        var count = view.Count;

        var writing = Task.WhenAll(Enumerable.Range(0, 3).Select(async writer =>
        {
            await using var other = await world.SignedInAsync(host);
            await other.RunAsync("SELECT INBOX");
            for (var i = 0; i < 6; i++)
            {
                await world.DeliverAsync($"new {writer} {i}");
                await other.RunAsync($"UID STORE {writer * 3 + i % 3 + 1} +FLAGS.SILENT (\\Deleted)");
                await other.RunAsync("EXPUNGE");
            }
        }));
        async Task SynchronizeAsync()
        {
            foreach (var line in (await watcher.RunAsync("NOOP")).Split('\n'))
            {
                var words = line.Split(' ');
                if (words is ["*", var sequence, "EXPUNGE"])
                {
                    Assert.InRange(int.Parse(sequence), 1, count);
                    count--;
                }
                else if (words is ["*", var total, "EXISTS"])
                {
                    Assert.True(int.Parse(total) >= count, line);
                    count = int.Parse(total);
                }
            }
        }
        while (!writing.IsCompleted) await SynchronizeAsync();
        await writing;
        await SynchronizeAsync();

        var expected = await world.Lab.ScalarAsync<string>("SELECT string_agg(uid::text, ' ' ORDER BY uid) FROM mail_entries");
        var search = (await watcher.CommandAsync("z", "UID SEARCH ALL"))[0];
        Assert.Equal("* SEARCH " + expected, search);
        Assert.Equal(expected.Split(' ').Length, count);
    }
}
