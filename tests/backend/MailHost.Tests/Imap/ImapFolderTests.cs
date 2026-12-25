// MailKit marks most of what a test reads as possibly null; a null would fail the assertion anyway.
#nullable disable warnings
using MailKit;
using MailKit.Net.Imap;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests.Imap;

/// <summary>Folders as a client manages them (009-FR-010, FR-015).</summary>
[Collection("DKIM signing")]
public sealed class ImapFolderTests : ImapHostFixture
{
    [Fact]
    public async Task A_new_mailbox_shows_its_folders_and_their_special_use()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        using var client = await world.ClientAsync(host);

        var folders = await client.GetFoldersAsync(client.PersonalNamespaces[0]);
        Assert.Equal(["Archive", "Drafts", "INBOX", "Junk", "Sent", "Trash"], folders.Select(x => x.FullName).Order(StringComparer.Ordinal));
        Assert.Equal('/', client.Inbox.DirectorySeparator);
        foreach (var (special, name) in new[]
        {
            (SpecialFolder.Sent, "Sent"), (SpecialFolder.Drafts, "Drafts"), (SpecialFolder.Trash, "Trash"),
            (SpecialFolder.Junk, "Junk"), (SpecialFolder.Archive, "Archive")
        })
            Assert.Equal(name, client.GetFolder(special).FullName);

        await using var wire = await world.SignedInAsync(host);
        var delimiter = await wire.CommandAsync("a", "LIST \"\" \"\"");
        Assert.Equal("* LIST (\\Noselect) \"/\" \"\"", delimiter[0]);
        var specialOnly = await wire.RunAsync("LIST (SPECIAL-USE) \"\" \"*\"");
        Assert.Contains("\\Sent) \"/\" \"Sent\"", specialOnly);
        Assert.DoesNotContain("INBOX", specialOnly);
        var list = await wire.RunAsync("LIST \"\" %");
        Assert.Contains("* LIST (\\HasNoChildren) \"/\" \"INBOX\"", list);
        Assert.Contains("* LIST (\\HasNoChildren \\Sent) \"/\" \"Sent\"", list);
        Assert.Contains("* LIST (\\HasNoChildren) \"/\" \"INBOX\"", await wire.RunAsync("LIST \"\" inbox"));
    }

    [Fact]
    public async Task Folders_are_created_listed_renamed_and_deleted()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        using var client = await world.ClientAsync(host);
        var root = client.GetFolder(client.PersonalNamespaces[0]);

        var clients = await root.CreateAsync("Clienti & Caffè", false);
        var acme = await clients.CreateAsync("Acme", true);
        Assert.Equal("Clienti & Caffè/Acme", acme.FullName);
        var names = (await client.GetFoldersAsync(client.PersonalNamespaces[0])).Select(x => x.FullName).ToArray();
        Assert.Contains("Clienti & Caffè/Acme", names);

        await using var wire = await world.SignedInAsync(host);
        Assert.Contains("* LIST (\\HasChildren) \"/\" \"Clienti &- Caff&AOg-\"", await wire.RunAsync("LIST \"\" Clienti*"));
        Assert.Contains("* LIST (\\HasNoChildren) \"/\" \"Clienti &- Caff&AOg-/Acme\"",
            await wire.RunAsync("LIST \"Clienti &- Caff&AOg-/\" %"));
        Assert.DoesNotContain("Acme", await wire.RunAsync("LIST \"\" %"));
        Assert.Contains("NO [ALREADYEXISTS]", await wire.RunAsync("CREATE inbox"));
        Assert.Contains("NO [CANNOT]", await wire.RunAsync("DELETE INBOX"));
        Assert.Contains("NO [CANNOT]", await wire.RunAsync("RENAME Sent Mine"));
        Assert.Contains("NO [CANNOT]", await wire.RunAsync("DELETE \"Clienti &- Caff&AOg-\""));
        Assert.Contains("NO [CANNOT]", await wire.RunAsync("CREATE Shared/x@mail.test/y"));
        Assert.Contains("NO [NONEXISTENT]", await wire.RunAsync("DELETE Nothing"));
        Assert.Contains("NO [NONEXISTENT]", await wire.RunAsync("SELECT Nothing"));
        // A trailing delimiter only announces that children will follow.
        Assert.Contains("OK ", await wire.RunAsync("CREATE Years/"));
        Assert.Contains("OK ", await wire.RunAsync("CREATE Years/2026"));

        await clients.RenameAsync(root, "Partners");
        names = (await client.GetFoldersAsync(client.PersonalNamespaces[0])).Select(x => x.FullName).ToArray();
        Assert.Contains("Partners/Acme", names);
        Assert.DoesNotContain("Clienti & Caffè", names);
        await (await client.GetFolderAsync("Partners/Acme")).DeleteAsync();
        await (await client.GetFolderAsync("Partners")).DeleteAsync();
        Assert.DoesNotContain((await client.GetFoldersAsync(client.PersonalNamespaces[0])), x => x.FullName.StartsWith("Partners"));
    }

    [Fact]
    public async Task Subscriptions_are_kept_and_listed_with_the_parents_that_lead_to_them()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.SignedInAsync(host);
        await wire.RunAsync("CREATE Projects");
        await wire.RunAsync("CREATE Projects/Alpha");
        Assert.Contains("\"Projects\"", await wire.RunAsync("LSUB \"\" *"));
        Assert.Contains("OK ", await wire.RunAsync("UNSUBSCRIBE Projects"));
        var top = await wire.RunAsync("LSUB \"\" %");
        Assert.Contains("* LSUB (\\Noselect \\HasChildren) \"/\" \"Projects\"", top);
        var all = await wire.RunAsync("LSUB \"\" *");
        Assert.Contains("\"Projects/Alpha\"", all);
        Assert.DoesNotContain("\"Projects\"\n", all);
        await wire.RunAsync("UNSUBSCRIBE Projects/Alpha");
        Assert.DoesNotContain("Projects", await wire.RunAsync("LSUB \"\" *"));
        await wire.RunAsync("SUBSCRIBE Projects/Alpha");
        Assert.Contains("\"Projects/Alpha\"", await wire.RunAsync("LSUB \"\" *"));
    }

    [Fact]
    public async Task Status_counts_without_opening_and_leaves_recent_messages_recent()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await world.DeliverAsync("one");
        await world.DeliverAsync("two", flags: Domains.Mail.Mailboxes.MessageFlags.Seen);
        using var client = await world.ClientAsync(host);
        var inbox = client.Inbox;
        for (var round = 0; round < 2; round++)
        {
            await inbox.StatusAsync(StatusItems.Count | StatusItems.Recent | StatusItems.Unread | StatusItems.UidNext |
                StatusItems.UidValidity);
            Assert.Equal((2, 2, 1, 3u), (inbox.Count, inbox.Recent, inbox.Unread, inbox.UidNext!.Value.Id));
            Assert.True(inbox.UidValidity > 0);
        }
        // The first session that opens the folder takes the recent messages.
        await inbox.OpenAsync(FolderAccess.ReadWrite);
        Assert.Equal((2, 2), (inbox.Count, inbox.Recent));
        using var second = await world.ClientAsync(host);
        await second.Inbox.OpenAsync(FolderAccess.ReadWrite);
        Assert.Equal((2, 0), (second.Inbox.Count, second.Inbox.Recent));
    }

    [Fact]
    public async Task Select_reports_the_state_of_the_folder()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await world.DeliverAsync("read", flags: Domains.Mail.Mailboxes.MessageFlags.Seen);
        await world.DeliverAsync("unread");
        await using var wire = await world.SignedInAsync(host);
        var select = await wire.RunAsync("SELECT INBOX");
        Assert.Contains("* FLAGS (\\Answered \\Flagged \\Deleted \\Seen \\Draft)", select);
        Assert.Contains("* OK [PERMANENTFLAGS (\\Answered \\Flagged \\Deleted \\Seen \\Draft \\*)]", select);
        Assert.Contains("* 2 EXISTS", select);
        Assert.Contains("* 2 RECENT", select);
        Assert.Contains("* OK [UNSEEN 2]", select);
        Assert.Contains("* OK [UIDVALIDITY ", select);
        Assert.Contains("* OK [UIDNEXT 3]", select);
        Assert.Contains("OK [READ-WRITE] SELECT completed", select);
        Assert.Contains("OK [READ-ONLY] EXAMINE completed", await wire.RunAsync("EXAMINE INBOX"));
        // A failed selection leaves nothing selected.
        await wire.RunAsync("SELECT Nothing");
        Assert.Contains("BAD ", await wire.RunAsync("FETCH 1 FLAGS"));
    }

    [Fact]
    public async Task A_folder_deleted_under_a_session_ends_it()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.SignedInAsync(host);
        await wire.RunAsync("CREATE Gone");
        await wire.RunAsync("SELECT Gone");
        await using var other = await world.SignedInAsync(host);
        Assert.Contains("OK ", await other.RunAsync("DELETE Gone"));
        await wire.SendAsync("a NOOP\r\n");
        Assert.StartsWith("* BYE ", await wire.ResponseAsync());
        await wire.ClosedAsync();
    }
}
