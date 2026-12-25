// MailKit marks most of what a test reads as possibly null; a null would fail the assertion anyway.
#nullable disable warnings
using System.Text;
using MailKit;
using MailKit.Net.Imap;
using MimeKit;
using Xunit;
using Flags = Rystem.CommunicationServices.Domains.Mail.Mailboxes.MessageFlags;

namespace Rystem.CommunicationServices.MailHost.Tests.Imap;

/// <summary>Reading, flagging, copying and removing messages (009-FR-010, FR-021).</summary>
[Collection("DKIM signing")]
public sealed class ImapMessageTests : ImapHostFixture
{
    internal static readonly string Mixed = string.Join("\r\n",
        "From: Bob Sender <bob@sender.test>",
        "To: Anna <anna@mail.test>, Team: carl@mail.test, dora@mail.test;",
        "Cc: =?utf-8?q?Jos=C3=A9?= <jose@mail.test>",
        "Subject: =?utf-8?q?Fattura_di_Natale?=",
        "Date: Fri, 25 Dec 2026 10:00:00 +0100",
        "Message-ID: <m1@sender.test>",
        "In-Reply-To: <m0@sender.test>",
        "X-Custom: first line",
        " second line",
        "MIME-Version: 1.0",
        "Content-Type: multipart/mixed; boundary=\"outer\"",
        "",
        "--outer",
        "Content-Type: text/plain; charset=utf-8",
        "",
        "Hello Anna,",
        "the invoice is attached.",
        "--outer",
        "Content-Type: application/pdf; name=\"invoice.pdf\"",
        "Content-Disposition: attachment; filename=\"invoice.pdf\"",
        "Content-Transfer-Encoding: base64",
        "",
        Convert.ToBase64String(Encoding.ASCII.GetBytes("%PDF-1.4 synthetic invoice")),
        "--outer",
        "Content-Type: message/rfc822",
        "",
        "From: old@sender.test",
        "Subject: the older message",
        "",
        "Older text.",
        "--outer--",
        "");

    private const MessageSummaryItems Everything = MessageSummaryItems.UniqueId | MessageSummaryItems.Flags |
        MessageSummaryItems.InternalDate | MessageSummaryItems.Size | MessageSummaryItems.Envelope | MessageSummaryItems.BodyStructure;

    private static async Task<IMailFolder> OpenAsync(ImapClient client, FolderAccess access = FolderAccess.ReadWrite)
    {
        await client.Inbox.OpenAsync(access);
        return client.Inbox;
    }

    private static string Text(MimeEntity entity) => ((TextPart)entity).Text.ReplaceLineEndings("\n");

    [Fact]
    public async Task Summaries_carry_envelope_structure_and_dates()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await world.DeliverAsync(raw: Encoding.UTF8.GetBytes(Mixed));
        using var client = await world.ClientAsync(host);
        var inbox = await OpenAsync(client);

        var summary = Assert.Single(await inbox.FetchAsync(0, -1, Everything));
        Assert.Equal((1u, (uint)Encoding.UTF8.GetByteCount(Mixed)), (summary.UniqueId.Id, summary.Size!.Value));
        Assert.Equal(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero), summary.InternalDate);
        var envelope = summary.Envelope;
        Assert.Equal(("Fattura di Natale", "m1@sender.test", "m0@sender.test"), (envelope.Subject, envelope.MessageId, envelope.InReplyTo));
        Assert.Equal(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.FromHours(1)), envelope.Date);
        Assert.Equal("Bob Sender <bob@sender.test>", envelope.From.ToString().Replace("\"", ""));
        Assert.Equal(envelope.From.ToString(), envelope.Sender.ToString());
        Assert.Equal(envelope.From.ToString(), envelope.ReplyTo.ToString());
        Assert.Equal(["anna@mail.test", "carl@mail.test", "dora@mail.test"], envelope.To.Mailboxes.Select(x => x.Address));
        Assert.Equal("Team", Assert.IsType<GroupAddress>(envelope.To[1]).Name);
        Assert.Equal("José", Assert.Single(envelope.Cc.Mailboxes).Name);

        var body = Assert.IsType<BodyPartMultipart>(summary.Body);
        Assert.Equal(("mixed", 3), (body.ContentType.MediaSubtype, body.BodyParts.Count));
        var text = Assert.IsType<BodyPartText>(body.BodyParts[0]);
        Assert.Equal(("1", "utf-8", 2u), (text.PartSpecifier, text.ContentType.Charset, text.Lines));
        var attachment = Assert.Single(summary.Attachments);
        Assert.Equal(("2", "invoice.pdf", "BASE64", "application/pdf"),
            (attachment.PartSpecifier, attachment.FileName, attachment.ContentTransferEncoding, attachment.ContentType.MimeType));
        var attached = Assert.IsType<BodyPartMessage>(body.BodyParts[2]);
        Assert.Equal("the older message", attached.Envelope!.Subject);
    }

    [Fact]
    public async Task Bodies_parts_and_headers_read_back_exactly()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        var raw = Encoding.UTF8.GetBytes(Mixed);
        await world.DeliverAsync(raw: raw);
        using var client = await world.ClientAsync(host);
        var inbox = await OpenAsync(client);
        var uid = new UniqueId(1);

        await using (var whole = await inbox.GetStreamAsync(uid, ""))
        {
            var copy = new MemoryStream();
            await whole.CopyToAsync(copy);
            Assert.Equal(raw, copy.ToArray());
        }
        var message = await inbox.GetMessageAsync(uid);
        Assert.Equal("Fattura di Natale", message.Subject);

        var summary = Assert.Single(await inbox.FetchAsync(0, -1, MessageSummaryItems.BodyStructure));
        Assert.Equal("Hello Anna,\nthe invoice is attached.", Text(await inbox.GetBodyPartAsync(uid, (BodyPartBasic)summary.TextBody)));
        var pdf = (MimePart)await inbox.GetBodyPartAsync(uid, summary.Attachments.Single());
        var content = new MemoryStream();
        await pdf.Content.DecodeToAsync(content);
        Assert.Equal("%PDF-1.4 synthetic invoice", Encoding.ASCII.GetString(content.ToArray()));

        var headers = await inbox.GetHeadersAsync(uid);
        Assert.Equal("first line second line", headers["X-Custom"]);

        async Task<string> Section(string section)
        {
            await using var stream = await inbox.GetStreamAsync(uid, section);
            return await new StreamReader(stream).ReadToEndAsync();
        }
        Assert.Equal("Older text.", await Section("3.1"));
        Assert.Equal("From: old@sender.test\r\nSubject: the older message\r\n\r\n", await Section("3.HEADER"));
        Assert.Equal("Older text.", await Section("3.TEXT"));
        Assert.Equal("Content-Type: message/rfc822\r\n\r\n", await Section("3.MIME"));
        Assert.StartsWith("From: old@sender.test", await Section("3"));
        Assert.StartsWith("--outer\r\n", await Section("TEXT"));
        Assert.EndsWith("multipart/mixed; boundary=\"outer\"\r\n\r\n", await Section("HEADER"));
    }

    [Fact]
    public async Task Sections_fields_and_partial_ranges_are_answered_as_asked()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        var raw = Encoding.UTF8.GetBytes(Mixed);
        await world.DeliverAsync(raw: raw);
        await using var wire = await world.SignedInAsync(host);
        await wire.RunAsync("SELECT INBOX");

        var fields = await wire.CommandAsync("a", "FETCH 1 BODY.PEEK[HEADER.FIELDS (SUBJECT x-custom missing)]");
        const string header = "Subject: =?utf-8?q?Fattura_di_Natale?=\r\nX-Custom: first line\r\n second line\r\n\r\n";
        Assert.Equal($"* 1 FETCH (BODY[HEADER.FIELDS (SUBJECT x-custom missing)] {{{header.Length}}}\r\n{header})", fields[0]);
        var not = await wire.RunAsync("FETCH 1 BODY.PEEK[HEADER.FIELDS.NOT (Subject X-Custom)]");
        Assert.DoesNotContain("Subject: ", not);
        Assert.Contains("Message-ID: <m1@sender.test>", not);

        Assert.StartsWith("* 1 FETCH (BODY[]<0> {10}\r\nFrom: Bob )", (await wire.CommandAsync("b", "FETCH 1 BODY.PEEK[]<0.10>"))[0]);
        Assert.StartsWith("* 1 FETCH (BODY[1]<6> {5}\r\nAnna,)", (await wire.CommandAsync("c", "FETCH 1 BODY.PEEK[1]<6.5>"))[0]);
        Assert.StartsWith($"* 1 FETCH (BODY[]<{raw.Length - 2}> {{2}}\r\n\r\n)",
            (await wire.CommandAsync("d", $"FETCH 1 BODY.PEEK[]<{raw.Length - 2}.100>"))[0]);
        Assert.Equal("* 1 FETCH (BODY[]<999999> \"\")", (await wire.CommandAsync("e", "FETCH 1 BODY.PEEK[]<999999.1>"))[0]);
        Assert.Equal("* 1 FETCH (BODY[9] NIL)", (await wire.CommandAsync("f", "FETCH 1 BODY.PEEK[9]"))[0]);
        Assert.Equal("* 1 FETCH (BODY[1.HEADER] NIL)", (await wire.CommandAsync("g", "FETCH 1 BODY.PEEK[1.HEADER]"))[0]);
        Assert.Equal($"* 1 FETCH (RFC822.SIZE {raw.Length} UID 1)", (await wire.CommandAsync("h", "UID FETCH 1 RFC822.SIZE"))[0]);
        var macro = await wire.RunAsync("FETCH 1 ALL");
        Assert.Contains("INTERNALDATE \"25-Dec-2026 10:00:00 +0000\"", macro);
        Assert.Contains("ENVELOPE (\"Fri, 25 Dec 2026 10:00:00 +0100\" \"=?utf-8?q?Fattura_di_Natale?=\"", macro);
        Assert.Contains("BODY (", await wire.RunAsync("FETCH 1 FULL"));
        Assert.Contains("RFC822.HEADER {", await wire.RunAsync("FETCH 1 RFC822.HEADER"));
        Assert.Contains("BAD ", await wire.RunAsync("FETCH 2 FLAGS"));
        Assert.Contains("BAD ", await wire.RunAsync("FETCH 1:2 FLAGS"));
        Assert.Contains("OK ", await wire.RunAsync("UID FETCH 500 FLAGS"));
    }

    [Theory]
    [InlineData("BODY[]", true)]
    [InlineData("BODY[TEXT]", true)]
    [InlineData("BODY[1]", true)]
    [InlineData("RFC822", true)]
    [InlineData("RFC822.TEXT", true)]
    [InlineData("BODY.PEEK[]", false)]
    [InlineData("RFC822.HEADER", false)]
    [InlineData("BODYSTRUCTURE", false)]
    public async Task Reading_a_body_marks_it_seen_unless_it_only_peeks(string item, bool seen)
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await world.DeliverAsync();
        await using var wire = await world.SignedInAsync(host);
        await wire.RunAsync("SELECT INBOX");
        var answer = await wire.RunAsync("FETCH 1 " + item);
        Assert.Contains("OK ", answer);
        Assert.Equal(seen, answer.Contains("\\Seen", StringComparison.Ordinal));
        Assert.Equal(seen ? 1L : 0L, await world.Lab.ScalarAsync<long>("SELECT count(*) FROM mail_entries WHERE flags & 1 = 1"));
        // Opened for examination, nothing changes.
        await world.Lab.ExecuteAsync("UPDATE mail_entries SET flags = 0");
        await wire.RunAsync("EXAMINE INBOX");
        Assert.Contains("OK ", await wire.RunAsync("FETCH 1 " + item));
        Assert.Equal(0L, await world.Lab.ScalarAsync<long>("SELECT count(*) FROM mail_entries WHERE flags & 1 = 1"));
    }

    [Fact]
    public async Task Flags_and_keywords_are_stored()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        await world.DeliverAsync("one");
        await world.DeliverAsync("two");
        using var client = await world.ClientAsync(host);
        var inbox = await OpenAsync(client);
        var first = new UniqueId(1);

        await inbox.AddFlagsAsync(first, MessageFlags.Seen | MessageFlags.Flagged, silent: true);
        await inbox.StoreAsync(first, new StoreFlagsRequest(StoreAction.Add, new HashSet<string> { "Work" }));
        var summary = Assert.Single(await inbox.FetchAsync(0, 0, MessageSummaryItems.Flags));
        Assert.Equal(MessageFlags.Seen | MessageFlags.Flagged, summary.Flags!.Value & ~MessageFlags.Recent);
        Assert.Equal(["Work"], summary.Keywords);
        await inbox.RemoveFlagsAsync(first, MessageFlags.Flagged, silent: false);
        await inbox.SetFlagsAsync(new UniqueId(2), MessageFlags.Answered | MessageFlags.Draft, silent: false);

        await using var wire = await world.SignedInAsync(host);
        await wire.RunAsync("SELECT INBOX");
        Assert.Equal("* 1 FETCH (FLAGS (\\Seen Work))", (await wire.CommandAsync("a", "FETCH 1 FLAGS"))[0]);
        var store = await wire.CommandAsync("b", "STORE 1:2 +FLAGS (\\Seen)");
        // Every message named is answered, changed or not.
        Assert.Equal(["* 1 FETCH (FLAGS (\\Seen Work))", "* 2 FETCH (FLAGS (\\Answered \\Seen \\Draft))", "b OK STORE completed"], store);
        Assert.Equal("c OK STORE completed", Assert.Single(await wire.CommandAsync("c", "STORE 1 +FLAGS.SILENT (\\Deleted)")));
        Assert.Equal("* 1 FETCH (FLAGS (\\Seen \\Deleted Work) UID 1)", (await wire.CommandAsync("d", "UID STORE 1 +FLAGS (Work)"))[0]);
        Assert.Contains("NO [LIMIT]", await wire.RunAsync("STORE 1 +FLAGS (" + string.Join(' ', Enumerable.Range(0, 40).Select(x => "k" + x)) + ")"));
        Assert.Contains("BAD ", await wire.RunAsync("STORE 3 +FLAGS (\\Seen)"));
    }

    [Fact]
    public async Task Copy_and_move_report_the_new_identifiers()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        foreach (var subject in new[] { "one", "two", "three" }) await world.DeliverAsync(subject);
        using var client = await world.ClientAsync(host);
        var inbox = await OpenAsync(client);
        var archive = client.GetFolder(SpecialFolder.Archive);
        var trash = client.GetFolder(SpecialFolder.Trash);

        var copied = await inbox.CopyToAsync(new UniqueIdSet([new UniqueId(1), new UniqueId(3)]), archive);
        Assert.Equal([(1u, 1u), (3u, 2u)], copied.Select(x => (x.Key.Id, x.Value.Id)));
        var moved = await inbox.MoveToAsync(new UniqueId(2), trash);
        Assert.Equal(1u, moved!.Value.Id);
        Assert.Equal(2, inbox.Count);
        await archive.OpenAsync(FolderAccess.ReadOnly);
        Assert.Equal(["one", "three"], (await archive.FetchAsync(0, -1, MessageSummaryItems.Envelope)).Select(x => x.Envelope.Subject));
        Assert.Equal("Plain body.\n", Text((await archive.GetMessageAsync(new UniqueId(2))).Body));

        await using var wire = await world.SignedInAsync(host);
        await wire.RunAsync("SELECT INBOX");
        Assert.Contains("NO [TRYCREATE]", await wire.RunAsync("COPY 1 Nothing"));
        Assert.Contains("NO [TRYCREATE]", await wire.RunAsync("MOVE 1 Nothing"));
        var move = await wire.CommandAsync("m", "MOVE 1:2 Archive");
        Assert.StartsWith("* OK [COPYUID ", move[0]);
        Assert.Contains(" 1,3 3:4]", move[0]);
        Assert.Equal(["* 1 EXPUNGE", "* 1 EXPUNGE", "m OK MOVE completed"], move[1..]);
    }

    [Fact]
    public async Task Expunge_close_and_unselect_remove_what_they_should()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        foreach (var subject in new[] { "one", "two", "three", "four" }) await world.DeliverAsync(subject);
        await using var wire = await world.SignedInAsync(host);
        await wire.RunAsync("SELECT INBOX");
        await wire.RunAsync("STORE 1,2,4 +FLAGS.SILENT (\\Deleted)");
        Assert.Equal(["* 4 EXPUNGE", "a OK UID EXPUNGE completed"], await wire.CommandAsync("a", "UID EXPUNGE 4,3"));
        Assert.Equal(["* 1 EXPUNGE", "* 1 EXPUNGE", "b OK EXPUNGE completed"], await wire.CommandAsync("b", "EXPUNGE"));
        await wire.RunAsync("STORE 1 +FLAGS.SILENT (\\Deleted)");
        Assert.Equal("c OK UNSELECT completed", Assert.Single(await wire.CommandAsync("c", "UNSELECT")));
        Assert.Equal(1L, await world.Lab.ScalarAsync<long>("SELECT count(*) FROM mail_entries"));
        await wire.RunAsync("EXAMINE INBOX");
        Assert.Contains("NO ", await wire.RunAsync("EXPUNGE"));
        Assert.Contains("NO ", await wire.RunAsync("STORE 1 +FLAGS (\\Seen)"));
        await wire.RunAsync("CLOSE");
        Assert.Equal(1L, await world.Lab.ScalarAsync<long>("SELECT count(*) FROM mail_entries"));
        await wire.RunAsync("SELECT INBOX");
        Assert.Equal("d OK CLOSE completed", Assert.Single(await wire.CommandAsync("d", "CLOSE")));
        Assert.Equal(0L, await world.Lab.ScalarAsync<long>("SELECT count(*) FROM mail_entries"));
        Assert.Contains("BAD ", await wire.RunAsync("EXPUNGE"));
    }

    [Fact]
    public async Task A_large_message_streams_and_a_large_folder_lists()
    {
        await using var world = await WorldAsync();
        await using var host = world.Start();
        var body = string.Join("\r\n", Enumerable.Range(0, 60_000).Select(x => $"line {x:d6} of a long message body"));
        var raw = Encoding.ASCII.GetBytes($"Subject: big\r\n\r\n{body}\r\n");
        await world.DeliverAsync(raw: raw);
        for (var i = 0; i < 130; i++) await world.DeliverAsync("small " + i);
        using var client = await world.ClientAsync(host);
        var inbox = await OpenAsync(client);
        await using var stream = await inbox.GetStreamAsync(new UniqueId(1), "");
        var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        Assert.Equal(raw, copy.ToArray());
        var all = await inbox.FetchAsync(0, -1, MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags);
        Assert.Equal(131, all.Count);
        Assert.Equal("small 129", all[^1].Envelope.Subject);
    }
}
