// MailKit marks most of what a test reads as possibly null; a null would fail the assertion anyway.
#nullable disable warnings
using System.Text;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MimeKit;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;
using Flags = Rystem.CommunicationServices.Domains.Mail.Mailboxes.MessageFlags;

namespace Rystem.CommunicationServices.MailHost.Tests.Imap;

/// <summary>SEARCH with every key of RFC 3501 and APPEND with its refusals (009-FR-020).</summary>
[Collection("DKIM signing")]
public sealed class ImapSearchAppendTests : ImapHostFixture
{
    private static byte[] Message(string from, string to, string subject, string body, string date, string extra = "") =>
        Encoding.UTF8.GetBytes($"From: {from}\r\nTo: {to}\r\n{extra}Subject: {subject}\r\nDate: {date}\r\n" +
            $"Content-Type: text/plain; charset=utf-8\r\n\r\n{body}\r\n");

    private async Task<(ImapWorld World, ImapWire Wire, Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Host)> SeededAsync()
    {
        var world = await WorldAsync();
        var host = world.Start();
        var store = await world.StoreAsync();
        var inbox = await world.FolderAsync("INBOX");
        async Task Add(byte[] raw, Flags flags, DateTimeOffset date, params string[] keywords) =>
            await store.AppendAsync(world.Context, inbox, new(new MemoryStream(raw), flags, keywords, date), CancellationToken.None);
        await Add(Message("Alice <alice@one.test>", "anna@mail.test", "Quarterly report", "The numbers of October.",
            "Mon, 05 Oct 2026 23:30:00 -0500"), Flags.Seen, new(2026, 10, 6, 4, 30, 0, TimeSpan.Zero));
        await Add(Message("Bruno <bruno@two.test>", "carla@mail.test", "=?utf-8?q?Caff=C3=A8?= corretto", "Lunch at noon.",
            "Tue, 10 Nov 2026 12:00:00 +0000", "Cc: anna@mail.test\r\nBcc: dora@mail.test\r\nX-Project: Apollo 11\r\n"),
            Flags.Flagged | Flags.Answered, new(2026, 11, 10, 12, 0, 0, TimeSpan.Zero), "Work");
        await Add(Message("Carla <carla@one.test>", "anna@mail.test", "Draft of the report", new string('x', 3000),
            "Fri, 25 Dec 2026 08:00:00 +0000"), Flags.Draft | Flags.Deleted, new(2026, 12, 25, 8, 0, 0, TimeSpan.Zero));
        var wire = await world.SignedInAsync(host);
        await wire.RunAsync("SELECT INBOX");
        return (world, wire, host);
    }

    [Theory]
    [InlineData("ALL", "1 2 3")]
    [InlineData("SEEN", "1")]
    [InlineData("UNSEEN", "2 3")]
    [InlineData("ANSWERED", "2")]
    [InlineData("UNANSWERED", "1 3")]
    [InlineData("FLAGGED", "2")]
    [InlineData("UNFLAGGED", "1 3")]
    [InlineData("DELETED", "3")]
    [InlineData("UNDELETED", "1 2")]
    [InlineData("DRAFT", "3")]
    [InlineData("UNDRAFT", "1 2")]
    [InlineData("KEYWORD work", "2")]
    [InlineData("UNKEYWORD Work", "1 3")]
    [InlineData("RECENT", "1 2 3")]
    [InlineData("NEW", "2 3")]
    [InlineData("OLD", "")]
    [InlineData("FROM alice", "1")]
    [InlineData("FROM ONE.TEST", "1 3")]
    [InlineData("TO anna", "1 3")]
    [InlineData("CC anna", "2")]
    [InlineData("BCC dora", "2")]
    [InlineData("SUBJECT report", "1 3")]
    [InlineData("SUBJECT {6+}\r\nCaffè", "2")]
    [InlineData("BODY lunch", "2")]
    [InlineData("BODY report", "")]
    [InlineData("TEXT report", "1 3")]
    [InlineData("TEXT apollo", "2")]
    [InlineData("TEXT october", "1")]
    [InlineData("HEADER x-project \"apollo 11\"", "2")]
    [InlineData("HEADER X-Project \"\"", "2")]
    [InlineData("HEADER Cc nobody", "")]
    [InlineData("SINCE 10-Nov-2026", "2 3")]
    [InlineData("BEFORE 10-Nov-2026", "1")]
    [InlineData("ON 10-Nov-2026", "2")]
    [InlineData("SENTON 5-Oct-2026", "1")]
    [InlineData("SENTSINCE 6-Oct-2026", "2 3")]
    [InlineData("SENTBEFORE 10-Nov-2026", "1")]
    [InlineData("LARGER 2000", "3")]
    [InlineData("SMALLER 2000", "1 2")]
    [InlineData("UID 2:*", "2 3")]
    [InlineData("2", "2")]
    [InlineData("2:3 SEEN", "")]
    [InlineData("OR SEEN FLAGGED", "1 2")]
    [InlineData("NOT SEEN", "2 3")]
    [InlineData("OR FROM alice (SUBJECT report DELETED)", "1 3")]
    [InlineData("NOT OR BODY lunch TEXT october", "3")]
    [InlineData("CHARSET UTF-8 SUBJECT {6+}\r\ncaffè", "2")]
    public async Task Search_keys_select_exactly(string query, string expected)
    {
        var (world, wire, host) = await SeededAsync();
        await using var _ = world;
        await using var __ = host;
        await using var ___ = wire;
        await wire.SendAsync($"a SEARCH {query}\r\n");
        var answer = await wire.UntilAsync("a");
        Assert.Equal("a OK SEARCH completed", answer[^1]);
        Assert.Equal(("* SEARCH " + expected).TrimEnd(), answer[0]);
    }

    [Theory]
    [InlineData("4")]
    [InlineData("OR SEEN 1:9")]
    public async Task A_sequence_number_that_does_not_exist_is_refused_as_in_FETCH(string query)
    {
        var (world, wire, host) = await SeededAsync();
        await using var _ = world;
        await using var __ = host;
        await using var ___ = wire;
        Assert.StartsWith("a BAD ", (await wire.CommandAsync("a", "SEARCH " + query))[^1]);
    }

    [Fact]
    public async Task Uid_search_and_MailKit_queries_answer_with_identifiers()
    {
        var (world, wire, host) = await SeededAsync();
        await using var _ = world;
        await using var __ = host;
        await using var ___ = wire;
        await wire.RunAsync("UID STORE 3 -FLAGS.SILENT (\\Deleted)");
        await wire.RunAsync("UID STORE 1 +FLAGS.SILENT (\\Deleted)");
        await wire.RunAsync("EXPUNGE");
        Assert.Equal("* SEARCH 2 3", (await wire.CommandAsync("a", "UID SEARCH ALL"))[0]);
        Assert.Equal("* SEARCH 1 2", (await wire.CommandAsync("b", "SEARCH ALL"))[0]);
        Assert.Contains("NO [BADCHARSET", await wire.RunAsync("SEARCH CHARSET KOI8-R ALL"));
        using var client = await world.ClientAsync(host);
        await client.Inbox.OpenAsync(FolderAccess.ReadOnly);
        var found = await client.Inbox.SearchAsync(SearchQuery.Or(SearchQuery.SubjectContains("Caffè"), SearchQuery.BodyContains("xxxx"))
            .And(SearchQuery.DeliveredAfter(new DateTime(2026, 11, 1))));
        Assert.Equal([2u, 3u], found.Select(x => x.Id));
    }

    [Fact]
    public async Task Append_stores_flags_and_date_and_reports_the_identifier()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        using var client = await world.ClientAsync(host);
        var drafts = client.GetFolder(SpecialFolder.Drafts);
        var message = await MimeMessage.LoadAsync(MailLab.Message("Mine", "Written here."));
        var date = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.FromHours(2));

        var uid = await drafts.AppendAsync(message, MessageFlags.Draft | MessageFlags.Seen, date);
        Assert.Equal(1u, uid!.Value.Id);
        await drafts.OpenAsync(FolderAccess.ReadWrite);
        Assert.Equal(drafts.UidValidity, uid.Value.Validity);
        var summary = Assert.Single(await drafts.FetchAsync(0, -1,
            MessageSummaryItems.Flags | MessageSummaryItems.InternalDate | MessageSummaryItems.Envelope));
        Assert.Equal((MessageFlags.Draft | MessageFlags.Seen, "Mine"), (summary.Flags!.Value & ~MessageFlags.Recent, summary.Envelope.Subject));
        Assert.Equal(date, summary.InternalDate);

        // Appending to the selected folder is announced at once.
        await using var wire = await world.SignedInAsync(host);
        await wire.RunAsync("SELECT Drafts");
        var raw = "Subject: second\r\n\r\nbody\r\n";
        Assert.Equal("+ Ready", (await wire.CommandAsync("a", $"APPEND Drafts (\\Flagged Work) {{{raw.Length}}}"))[^1]);
        await wire.SendAsync(raw + "\r\n");
        var answer = await wire.UntilAsync("a");
        Assert.Equal("* 2 EXISTS", answer[0]);
        Assert.StartsWith("a OK [APPENDUID ", answer[^1]);
        Assert.EndsWith(" 2] APPEND completed", answer[^1]);
        Assert.Contains("(FLAGS (\\Flagged \\Recent Work)", await wire.RunAsync("FETCH 2 FLAGS"));
    }

    [Theory]
    [InlineData("quota", "NO [OVERQUOTA]")]
    [InlineData("too-large", "NO [TOOBIG]")]
    [InlineData("no-folder", "NO [TRYCREATE]")]
    [InlineData("scanner-missing", "NO [UNAVAILABLE]")]
    [InlineData("infected", "NO [CANNOT]")]
    [InlineData("storage", "NO [UNAVAILABLE]")]
    public async Task A_refused_append_changes_nothing(string fault, string reply)
    {
        await using var world = await WorldAsync(malwareScan: fault is "scanner-missing" or "infected" ? 1 : 0);
        await using var clamd = new FakeClamd(fault == "infected" ? "stream: Synthetic FOUND" : "stream: OK");
        var settings = fault == "infected"
            ? new (string, string?)[] { ("ContentScanner:Clamd:Host", "127.0.0.1"), ("ContentScanner:Clamd:Port", clamd.Port.ToString()) }
            : [];
        if (fault == "quota") await world.Lab.ExecuteAsync("UPDATE mail_mailboxes SET quota_bytes = 10");
        if (fault == "too-large") await world.Lab.ExecuteAsync("UPDATE mail_settings SET max_message_bytes = 1048576");
        await using var host = world.Start(settings);
        if (fault == "storage")
        {
            // The store can no longer write its objects.
            Directory.Delete(world.Lab.Folder, true);
            await File.WriteAllTextAsync(world.Lab.Folder, "not a folder");
        }
        await using var wire = await world.SignedInAsync(host);
        var raw = "Subject: x\r\n\r\n" + new string('y', fault == "too-large" ? 1_100_000 : 100) + "\r\n";
        var folder = fault == "no-folder" ? "Nothing" : "INBOX";
        var first = (await wire.CommandAsync("a", $"APPEND {folder} {{{raw.Length}}}"))[^1];
        if (first.StartsWith('+'))
        {
            await wire.SendAsync(raw + "\r\n");
            first = (await wire.UntilAsync("a"))[^1];
        }
        Assert.StartsWith("a " + reply, first);
        Assert.Equal(0L, await world.Lab.ScalarAsync<long>("SELECT count(*) FROM mail_entries"));
        Assert.StartsWith("b OK ", (await wire.CommandAsync("b", "NOOP"))[^1]);
        if (fault == "storage")
        {
            File.Delete(world.Lab.Folder);
            Directory.CreateDirectory(world.Lab.Folder);
        }
    }

    [Theory]
    [InlineData("APPEND INBOX {5000+}", "* BYE ")]
    [InlineData("APPEND INBOX {99999999999}", "a NO [TOOBIG]")]
    [InlineData("APPEND INBOX {0}", "a BAD ")]
    public async Task An_append_that_cannot_be_right_is_answered_before_any_octet(string command, string reply)
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.SignedInAsync(host);
        await wire.SendAsync($"a {command}\r\n");
        Assert.StartsWith(reply, await wire.ResponseAsync());
    }

    [Fact]
    public async Task A_small_non_synchronizing_append_is_read_without_asking()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await using var wire = await world.SignedInAsync(host);
        var raw = "Subject: x\r\n\r\nbody\r\n";
        await wire.SendAsync($"a APPEND INBOX {{{raw.Length}+}}\r\n{raw}\r\n");
        Assert.StartsWith("a OK [APPENDUID ", (await wire.UntilAsync("a"))[^1]);
        // A refused one is still read to its end, so nothing of it becomes a command.
        await wire.SendAsync($"b APPEND Nothing {{{raw.Length}+}}\r\n{raw}\r\n");
        Assert.StartsWith("b NO [TRYCREATE]", (await wire.UntilAsync("b"))[^1]);
        await wire.SendAsync("c APPEND INBOX {18+}\r\nc LOGOUT\r\nc NOOP\r\n extra\r\n");
        Assert.StartsWith("c BAD ", (await wire.UntilAsync("c"))[^1]);
        Assert.StartsWith("d OK ", (await wire.CommandAsync("d", "NOOP"))[^1]);
        Assert.Equal(1L, await world.Lab.ScalarAsync<long>("SELECT count(*) FROM mail_entries"));
    }
}
