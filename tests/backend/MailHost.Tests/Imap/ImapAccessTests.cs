// MailKit marks most of what a test reads as possibly null; a null would fail the assertion anyway.
#nullable disable warnings
using MailKit;
using MailKit.Net.Imap;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Imap;

/// <summary>Shared mailboxes, rights and storage failures (009-AC-08, FR-014, FR-021).</summary>
[Collection("DKIM signing")]
public sealed class ImapAccessTests : ImapHostFixture
{
    private const string Shared = "Shared/info@mail.test";

    [Fact]
    public async Task Shared_mailboxes_appear_in_their_namespace()
    {
        await using var world = await WorldAsync();
        var (_, clerk) = await world.SharedAsync(rights: 1);
        // A grant to send as a mailbox does not open it.
        await world.SharedAsync(rights: 4, address: "sales@mail.test");
        await world.DeliverAsync("For everyone", context: clerk);
        await using var host = world.Start();
        using var client = await world.ClientAsync(host);

        var shared = Assert.Single(client.SharedNamespaces);
        Assert.Equal("Shared/", shared.Path + "/");
        var folders = await client.GetFoldersAsync(shared);
        Assert.Contains(folders, x => x.FullName == Shared + "/INBOX");
        Assert.DoesNotContain(folders, x => x.FullName.Contains("sales", StringComparison.Ordinal));

        await using var wire = await world.SignedInAsync(host);
        Assert.Equal("* NAMESPACE ((\"\" \"/\")) NIL ((\"Shared/\" \"/\"))", (await wire.CommandAsync("a", "NAMESPACE"))[0]);
        var list = await wire.RunAsync("LIST \"\" *");
        Assert.Contains("* LIST (\\Noselect \\HasChildren) \"/\" \"Shared\"", list);
        Assert.Contains($"* LIST (\\Noselect \\HasChildren) \"/\" \"{Shared}\"", list);
        Assert.Contains($"* LIST (\\HasNoChildren) \"/\" \"{Shared}/INBOX\"", list);
        // The special folders of another mailbox are not the user's own.
        Assert.Contains($"* LIST (\\HasNoChildren) \"/\" \"{Shared}/Sent\"", list);
        Assert.Contains("NO ", await wire.RunAsync($"SELECT {Shared}"));
        var folder = await client.GetFolderAsync(Shared + "/INBOX");
        await folder.OpenAsync(FolderAccess.ReadOnly);
        Assert.Equal("For everyone", (await folder.GetMessageAsync(new UniqueId(1))).Subject);
    }

    [Fact]
    public async Task Read_only_access_is_reported_and_nothing_can_be_changed()
    {
        await using var world = await WorldAsync();
        var (mailbox, clerk) = await world.SharedAsync(rights: 1);
        await world.DeliverAsync("shared", context: clerk, flags: Domains.Mail.Mailboxes.MessageFlags.Deleted);
        await world.DeliverAsync("own");
        await using var host = world.Start();
        await using var wire = await world.SignedInAsync(host);
        var state = () => world.Lab.ScalarAsync<string>($"""
            SELECT string_agg(f.name || ':' || f.subscribed::text || ':' || coalesce(e.flags::text || e.recent::text, ''), ',' ORDER BY f.name, e.uid)
            FROM mail_folders f LEFT JOIN mail_entries e ON e.folder_id = f.id WHERE f.mailbox_id = '{mailbox}'
            """);
        var before = await state();

        var select = await wire.RunAsync($"SELECT {Shared}/INBOX");
        Assert.Contains("OK [READ-ONLY] SELECT completed", select);
        Assert.Contains("* OK [PERMANENTFLAGS ()]", select);
        foreach (var command in new[]
        {
            "STORE 1 +FLAGS (\\Seen)", "UID STORE 1 -FLAGS (\\Deleted)", "EXPUNGE", "UID EXPUNGE 1", "MOVE 1 INBOX",
            $"MOVE 1 {Shared}/Trash", $"COPY 1 {Shared}/Trash", $"CREATE {Shared}/New", $"DELETE {Shared}/Trash",
            $"RENAME {Shared}/Trash {Shared}/Bin", $"UNSUBSCRIBE {Shared}/INBOX"
        })
            Assert.Contains("NO [NOPERM]", await wire.RunAsync(command));
        Assert.Contains("NO [NOPERM]", await wire.RunAsync($"APPEND {Shared}/INBOX {{10}}"));
        Assert.Contains("OK ", await wire.RunAsync("FETCH 1 BODY[]"));
        Assert.Contains("OK ", await wire.RunAsync("CLOSE"));
        Assert.Equal(before, await state());

        // Reading out of a shared mailbox into one's own is allowed.
        await wire.RunAsync($"SELECT {Shared}/INBOX");
        Assert.Contains("OK [COPYUID ", await wire.RunAsync("COPY 1 Archive"));
        Assert.Equal(1L, await world.Lab.ScalarAsync<long>(
            $"SELECT count(*) FROM mail_entries WHERE mailbox_id = '{world.Mailbox}' AND folder_id IN (SELECT id FROM mail_folders WHERE name='Archive')"));
    }

    [Fact]
    public async Task With_write_access_messages_move_between_mailboxes()
    {
        await using var world = await WorldAsync();
        var (mailbox, _) = await world.SharedAsync(rights: 3);
        await world.DeliverAsync("one");
        await world.DeliverAsync("two", flags: Domains.Mail.Mailboxes.MessageFlags.Flagged);
        await using var host = world.Start();
        using var client = await world.ClientAsync(host);
        await client.Inbox.OpenAsync(FolderAccess.ReadWrite);
        var target = await client.GetFolderAsync(Shared + "/INBOX");

        var moved = await client.Inbox.MoveToAsync(new UniqueIdSet([new UniqueId(1), new UniqueId(2)]), target);

        Assert.Equal(2, moved.Count);
        Assert.Equal(0, client.Inbox.Count);
        await target.OpenAsync(FolderAccess.ReadWrite);
        var summaries = await target.FetchAsync(0, -1, MessageSummaryItems.Envelope | MessageSummaryItems.Flags |
            MessageSummaryItems.InternalDate);
        Assert.Equal(["one", "two"], summaries.Select(x => x.Envelope.Subject));
        Assert.True(summaries[1].Flags!.Value.HasFlag(MessageFlags.Flagged));
        Assert.Equal(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero), summaries[1].InternalDate);
        Assert.Equal(2L, await world.Lab.ScalarAsync<long>($"SELECT count(*) FROM mail_entries WHERE mailbox_id = '{mailbox}'"));
    }

    [Fact]
    public async Task A_grant_taken_away_while_selected_ends_the_session()
    {
        await using var world = await WorldAsync();
        var (mailbox, clerk) = await world.SharedAsync(rights: 3);
        await world.DeliverAsync(context: clerk);
        await using var host = world.Start();
        await using var wire = await world.SignedInAsync(host);
        await wire.RunAsync($"SELECT {Shared}/INBOX");
        await world.Lab.ExecuteAsync($"DELETE FROM mail_grants WHERE mailbox_id='{mailbox}' AND principal_id='{world.Anna}'");
        await wire.SendAsync("a NOOP\r\n");
        Assert.StartsWith("* BYE ", await wire.ResponseAsync());
        await wire.ClosedAsync();
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("altered")]
    public async Task Content_that_cannot_be_read_is_never_shown_as_complete(string damage)
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await world.DeliverAsync(body: new string('z', 300_000));
        var file = Assert.Single(Directory.GetFiles(world.Lab.Folder, "*", SearchOption.AllDirectories));
        await using var wire = await world.SignedInAsync(host);
        await wire.RunAsync("SELECT INBOX");
        if (damage == "missing") File.Delete(file);
        else
        {
            // Near the end, so that the beginning still opens.
            var bytes = await File.ReadAllBytesAsync(file);
            bytes[^100] ^= 1;
            await File.WriteAllBytesAsync(file, bytes);
        }
        await wire.SendAsync("a FETCH 1 BODY.PEEK[]\r\n");
        var responses = new List<string>();
        while (await wire.ResponseAsync() is { } response)
        {
            responses.Add(response);
            if (response.StartsWith("a ", StringComparison.Ordinal)) break;
        }
        // Either a refusal, or the connection closes inside the literal: nothing is reported as complete.
        Assert.DoesNotContain(responses, x => x.StartsWith("a OK", StringComparison.Ordinal));
        Assert.DoesNotContain(responses, x => x.Contains("BODY[]", StringComparison.Ordinal));
        if (damage == "missing")
        {
            Assert.StartsWith("a NO [UNAVAILABLE]", responses[^1]);
            Assert.StartsWith("b OK ", (await wire.CommandAsync("b", "NOOP"))[^1]);
        }
    }
}
