using System.Text;
using Rystem.CommunicationServices.Domains.Mail.Imap;
using Rystem.CommunicationServices.Domains.Mail.Mailboxes;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class ImapParserTests
{
    // "|literal|" marks the octets of a literal inside the line.
    private static ImapPart[] Parts(string text) => text.Split('|')
        .Select((x, i) => new ImapPart(Encoding.UTF8.GetBytes(x), i % 2 == 1)).ToArray();

    private static ImapCommand Command(string text)
    {
        var parsed = ImapCommandParser.Parse(Parts(text));
        Assert.Equal(ImapParseError.None, parsed.Error);
        return parsed.Command!;
    }

    private static ImapParseError Error(string text) => ImapCommandParser.Parse(Parts(text)).Error;

    [Theory]
    [InlineData("a CAPABILITY", ImapVerb.Capability)]
    [InlineData("a noop", ImapVerb.Noop)]
    [InlineData("a LOGOUT", ImapVerb.Logout)]
    [InlineData("a CHECK", ImapVerb.Check)]
    [InlineData("a CLOSE", ImapVerb.Close)]
    [InlineData("a EXPUNGE", ImapVerb.Expunge)]
    [InlineData("a IDLE", ImapVerb.Idle)]
    [InlineData("a NAMESPACE", ImapVerb.Namespace)]
    [InlineData("a UNSELECT", ImapVerb.Unselect)]
    public void Commands_without_arguments(string line, ImapVerb verb)
    {
        var parsed = ImapCommandParser.Parse(Parts(line));
        Assert.Equal(("a", verb, ImapParseError.None), (parsed.Tag, parsed.Command?.Verb, parsed.Error));
        Assert.Equal(ImapParseError.Syntax, Error(line + " extra"));
    }

    [Theory]
    [InlineData("", null)]
    [InlineData(" ", null)]
    [InlineData("+ NOOP", null)]
    [InlineData("a+b NOOP", null)]
    [InlineData("\"a\" NOOP", null)]
    [InlineData("a", "a")]
    [InlineData("a  NOOP", "a")]
    public void A_line_without_a_command_is_a_syntax_error(string line, string? tag)
    {
        var parsed = ImapCommandParser.Parse(Parts(line));
        Assert.Equal((tag, ImapParseError.Syntax), (parsed.Tag, parsed.Error));
    }

    [Theory]
    [InlineData("a XYZZY")]
    [InlineData("a STARTTLS")]
    [InlineData("a ENABLE CONDSTORE")]
    [InlineData("a UID NOOP")]
    [InlineData("a DONE")]
    public void Unknown_commands_are_told_apart(string line) => Assert.Equal(ImapParseError.UnknownCommand, Error(line));

    [Theory]
    [InlineData("a LOGIN anna@mail.test secret", "anna@mail.test", "secret")]
    [InlineData("a LOGIN \"anna@mail.test\" \"se\\\"cr\\\\et x\"", "anna@mail.test", "se\"cr\\et x")]
    [InlineData("a LOGIN |anna@mail.test| |pa ss{3}|", "anna@mail.test", "pa ss{3}")]
    [InlineData("a LOGIN user]x pw]", "user]x", "pw]")]
    public void Login_takes_atoms_quoted_strings_and_literals(string line, string user, string secret)
    {
        var command = Command(line);
        Assert.Equal((user, secret), (command.User, command.Secret));
        Assert.DoesNotContain("secret", command.ToString());
    }

    [Theory]
    [InlineData("a LOGIN anna")]
    [InlineData("a LOGIN anna \"open")]
    [InlineData("a LOGIN anna \"bad\\x\"")]
    [InlineData("a LOGIN an(na x")]
    [InlineData("a LOGIN an%na x")]
    [InlineData("a LOGIN anna x ")]
    [InlineData("a LOGIN anna|x|")]
    [InlineData("a LOGIN |an\0na| x")]
    public void Broken_strings_are_refused(string line) => Assert.Equal(ImapParseError.Syntax, Error(line));

    [Fact]
    public void Authenticate_takes_a_mechanism_and_an_optional_initial_response()
    {
        Assert.Equal(("PLAIN", (string?)null), (Command("a AUTHENTICATE plain").Argument, Command("a AUTHENTICATE plain").InitialResponse));
        Assert.Equal("AGEAYg==", Command("a AUTHENTICATE PLAIN AGEAYg==").InitialResponse);
        Assert.Equal("=", Command("a AUTHENTICATE PLAIN =").InitialResponse);
        Assert.Equal(ImapParseError.Syntax, Error("a AUTHENTICATE PLAIN a b"));
    }

    [Theory]
    [InlineData("a SELECT inbox", ImapVerb.Select, "inbox")]
    [InlineData("a EXAMINE \"Sent\"", ImapVerb.Examine, "Sent")]
    [InlineData("a CREATE Clienti/Caff&AOg-", ImapVerb.Create, "Clienti/Caffè")]
    [InlineData("a DELETE \"A &- B\"", ImapVerb.Delete, "A & B")]
    [InlineData("a SUBSCRIBE |Old mail|", ImapVerb.Subscribe, "Old mail")]
    [InlineData("a UNSUBSCRIBE x", ImapVerb.Unsubscribe, "x")]
    public void Mailbox_commands_decode_the_name(string line, ImapVerb verb, string mailbox)
    {
        var command = Command(line);
        Assert.Equal((verb, mailbox), (command.Verb, command.Mailbox));
    }

    [Theory]
    [InlineData("a SELECT Caff&AOg")]
    [InlineData("a SELECT Caffè")]
    [InlineData("a SELECT")]
    public void Invalid_mailbox_names_are_refused(string line) => Assert.Equal(ImapParseError.Syntax, Error(line));

    [Fact]
    public void Rename_list_status_and_id()
    {
        var rename = Command("a RENAME a \"b c\"");
        Assert.Equal(("a", "b c"), (rename.Mailbox, rename.Argument));
        var list = Command("a LIST \"\" Shared/%/*");
        Assert.Equal((ImapVerb.List, "", "Shared/%/*"), (list.Verb, list.Mailbox, list.Argument));
        Assert.Equal((ImapVerb.Lsub, "ref/", "a b"), (Command("a LSUB ref/ \"a b\"").Verb, "ref/", Command("a LSUB ref/ \"a b\"").Argument));
        // The SPECIAL-USE options clients send (RFC 6154 6); other extended options are not offered.
        Assert.True(Command("a LIST (SPECIAL-USE) \"\" \"*\"").SpecialUseOnly);
        Assert.False(Command("a LIST () \"\" %").SpecialUseOnly);
        Assert.False(Command("a LIST \"\" * RETURN (SPECIAL-USE CHILDREN)").SpecialUseOnly);
        Assert.Equal(ImapParseError.Syntax, Error("a LIST (SUBSCRIBED) \"\" *"));
        Assert.Equal(ImapParseError.Syntax, Error("a LIST \"\" * RETURN (STATUS (MESSAGES))"));
        Assert.Equal(ImapParseError.Syntax, Error("a LSUB (SPECIAL-USE) \"\" *"));
        var status = Command("a STATUS INBOX (MESSAGES recent UIDNEXT UIDVALIDITY UNSEEN DELETED DELETED-STORAGE APPENDLIMIT)");
        Assert.Equal((ImapStatusItems)255, status.Status);
        Assert.Equal(ImapParseError.Syntax, Error("a STATUS INBOX ()"));
        Assert.Equal(ImapParseError.Syntax, Error("a STATUS INBOX (HIGHESTMODSEQ)"));
        Assert.Equal(ImapVerb.Id, Command("a ID NIL").Verb);
        Assert.Equal(ImapVerb.Id, Command("a ID (\"name\" \"client\" \"version\" NIL)").Verb);
        Assert.Equal(ImapParseError.Syntax, Error("a ID (\"name\")"));
        Assert.Equal(ImapParseError.Syntax, Error("a ID (" + string.Join(' ', Enumerable.Repeat("\"k\" \"v\"", 31)) + ")"));
        Assert.Equal((ImapVerb.GetQuota, ""), (Command("a GETQUOTA \"\"").Verb, Command("a GETQUOTA \"\"").Mailbox));
        Assert.Equal(ImapVerb.GetQuotaRoot, Command("a GETQUOTAROOT INBOX").Verb);
        Assert.Equal(ImapVerb.SetQuota, Command("a SETQUOTA \"\" (STORAGE 1)").Verb);
    }

    [Fact]
    public void Sequence_sets_are_bounded()
    {
        var command = Command("a FETCH 1,3:5,*:7 UID");
        Assert.Equal([(1L, 1L), (3L, 5L), (7L, 9L)], command.Set!.Ranges(9));
        Assert.Equal(ImapVerb.Fetch, Command("a FETCH " + string.Join(',', Enumerable.Repeat("1", 1000)) + " UID").Verb);
        Assert.Equal(ImapParseError.Syntax, Error("a FETCH " + string.Join(',', Enumerable.Repeat("1", 1001)) + " UID"));
        foreach (var set in new[] { "0", "1:", ":1", "1::2", "a", "-1", "1,,2", "4294967296" })
            Assert.Equal(ImapParseError.Syntax, Error($"a FETCH {set} UID"));
    }

    private static string Items(string line) => string.Join(" ", Command(line).Fetch.Select(x => x.Kind == ImapFetchKind.Section
        ? $"{(x.Peek ? "PEEK" : "BODY")}[{string.Join('.', x.Part)}:{x.Text}:{string.Join(',', x.Fields)}]<{x.Offset}.{x.Count}>"
        : x.Kind.ToString()));

    [Theory]
    [InlineData("a FETCH 1 ALL", "Flags InternalDate Rfc822Size Envelope")]
    [InlineData("a FETCH 1 fast", "Flags InternalDate Rfc822Size")]
    [InlineData("a FETCH 1 FULL", "Flags InternalDate Rfc822Size Envelope Body")]
    [InlineData("a FETCH 1 (UID BODY BODYSTRUCTURE RFC822 RFC822.HEADER RFC822.TEXT)",
        "Uid Body BodyStructure Rfc822 Rfc822Header Rfc822Text")]
    [InlineData("a FETCH 1 BODY[]", "BODY[:None:]<.>")]
    [InlineData("a FETCH 1 body.peek[header]", "PEEK[:Header:]<.>")]
    [InlineData("a FETCH 1 (BODY[TEXT]<0.100> BODY.PEEK[1.2.MIME])", "BODY[:Text:]<0.100> PEEK[1.2:Mime:]<.>")]
    [InlineData("a FETCH 1 BODY.PEEK[HEADER.FIELDS (Date From \"Message-ID\")]", "PEEK[:HeaderFields:Date,From,Message-ID]<.>")]
    [InlineData("a FETCH 1 BODY[2.HEADER.FIELDS.NOT (Received)]<5.6>", "BODY[2:HeaderFieldsNot:Received]<5.6>")]
    [InlineData("a FETCH 1 BODY[3.1]", "BODY[3.1:None:]<.>")]
    public void Fetch_items_and_sections(string line, string expected) => Assert.Equal(expected, Items(line));

    [Theory]
    [InlineData("a FETCH 1")]
    [InlineData("a FETCH 1 ()")]
    [InlineData("a FETCH 1 (ALL)")]
    [InlineData("a FETCH 1 BODY.PEEK")]
    [InlineData("a FETCH 1 BODY[MIME]")]
    [InlineData("a FETCH 1 BODY[0]")]
    [InlineData("a FETCH 1 BODY[1.]")]
    [InlineData("a FETCH 1 BODY[HEADER.FIELDS]")]
    [InlineData("a FETCH 1 BODY[HEADER.FIELDS ()]")]
    [InlineData("a FETCH 1 BODY[HEADER.FIELDS (\"a b\")]")]
    [InlineData("a FETCH 1 BODY[HEADER.FIELDS (a:)]")]
    [InlineData("a FETCH 1 BODY[TEXT")]
    [InlineData("a FETCH 1 BODY[TEXT]<1>")]
    [InlineData("a FETCH 1 BODY[TEXT]<1.0>")]
    [InlineData("a FETCH 1 BODY[1.1.1.1.1.1.1.1.1.1.1.1.1.1.1.1.1.1.1.1.1]")]
    [InlineData("a FETCH 1 MODSEQ")]
    public void Broken_fetch_requests_are_refused(string line) => Assert.Equal(ImapParseError.Syntax, Error(line));

    [Fact]
    public void Too_many_fetch_items_are_refused() =>
        Assert.Equal(ImapParseError.Syntax, Error("a FETCH 1 (" + string.Join(' ', Enumerable.Repeat("UID", 51)) + ")"));

    [Fact]
    public void Uid_variants_are_marked()
    {
        var fetch = Command("a UID FETCH 1:* FLAGS");
        Assert.True(fetch.Uid);
        Assert.Equal(ImapVerb.Fetch, fetch.Verb);
        Assert.True(Command("a UID SEARCH ALL").Uid);
        Assert.Equal((ImapVerb.Copy, "Trash"), (Command("a UID COPY 1 Trash").Verb, Command("a UID COPY 1 Trash").Mailbox));
        Assert.Equal((ImapVerb.Move, false), (Command("a MOVE 1 Trash").Verb, Command("a MOVE 1 Trash").Uid));
        Assert.Equal(ImapVerb.Expunge, Command("a UID EXPUNGE 3:4").Verb);
        Assert.NotNull(Command("a UID EXPUNGE 3:4").Set);
        Assert.Equal(ImapParseError.Syntax, Error("a UID EXPUNGE"));
        Assert.False(Command("a STORE 1 +FLAGS \\Seen").Uid);
    }

    [Theory]
    [InlineData("a STORE 1 FLAGS (\\Seen $Forwarded)", ImapStoreMode.Replace, false, MessageFlags.Seen, "$Forwarded")]
    [InlineData("a STORE 1 +flags.silent \\deleted \\Flagged", ImapStoreMode.Add, true, MessageFlags.Deleted | MessageFlags.Flagged, "")]
    [InlineData("a STORE 1 -FLAGS (\\Answered \\Draft Work)", ImapStoreMode.Remove, false, MessageFlags.Answered | MessageFlags.Draft, "Work")]
    [InlineData("a STORE 1 FLAGS ()", ImapStoreMode.Replace, false, MessageFlags.None, "")]
    public void Store_changes(string line, ImapStoreMode mode, bool silent, MessageFlags flags, string keywords)
    {
        var store = Command(line).Store!;
        Assert.Equal((mode, silent, flags, keywords), (store.Mode, store.Silent, store.Flags, string.Join(' ', store.Keywords)));
    }

    [Theory]
    [InlineData("a STORE 1 FLAGS")]
    [InlineData("a STORE 1 FLAGS (\\Recent)")]
    [InlineData("a STORE 1 FLAGS (\\Unknown)")]
    [InlineData("a STORE 1 FLAGS (\\*)")]
    [InlineData("a STORE 1 FLAGS (a{b)")]
    [InlineData("a STORE 1 *FLAGS ()")]
    public void Broken_stores_are_refused(string line) => Assert.Equal(ImapParseError.Syntax, Error(line));

    private static string Show(ImapSearchKey key) => key.Op switch
    {
        ImapSearchOp.And or ImapSearchOp.Or or ImapSearchOp.Not => $"{key.Op}({string.Join(",", key.Keys.Select(Show))})",
        ImapSearchOp.Header => $"Header[{key.Field}={key.Value}]",
        ImapSearchOp.Before or ImapSearchOp.On or ImapSearchOp.Since or ImapSearchOp.SentBefore or ImapSearchOp.SentOn
            or ImapSearchOp.SentSince => $"{key.Op}={key.Date:yyyy-MM-dd}",
        ImapSearchOp.Larger or ImapSearchOp.Smaller => $"{key.Op}={key.Number}",
        ImapSearchOp.Uid or ImapSearchOp.Sequence => $"{key.Op}={string.Join(";", key.Set!.Ranges(99))}",
        _ => key.Value.Length > 0 ? $"{key.Op}={key.Value}" : key.Op.ToString()
    };

    [Theory]
    [InlineData("a SEARCH ALL", "All")]
    [InlineData("a SEARCH UNSEEN SINCE 1-Jan-2026", "And(Unseen,Since=2026-01-01)")]
    [InlineData("a SEARCH OR FROM a NOT SUBJECT \"b c\"", "Or(From=a,Not(Subject=b c))")]
    [InlineData("a SEARCH (SEEN FLAGGED) 2:3", "And(And(Seen,Flagged),Sequence=(2, 3))")]
    [InlineData("a SEARCH HEADER X-Id \"\" UID 5:* LARGER 10 SMALLER 20", "And(Header[X-Id=],Uid=(5, 99),Larger=10,Smaller=20)")]
    [InlineData("a SEARCH BEFORE \"31-dec-2026\" ON 5-Feb-2026 SENTBEFORE 1-Mar-2026 SENTON 1-Mar-2026 SENTSINCE 1-Mar-2026",
        "And(Before=2026-12-31,On=2026-02-05,SentBefore=2026-03-01,SentOn=2026-03-01,SentSince=2026-03-01)")]
    [InlineData("a SEARCH ANSWERED BCC x BODY y CC z DELETED DRAFT KEYWORD k NEW OLD RECENT",
        "And(Answered,Bcc=x,Body=y,Cc=z,Deleted,Draft,Keyword=k,New,Old,Recent)")]
    [InlineData("a SEARCH TEXT t TO u UNANSWERED UNDELETED UNDRAFT UNFLAGGED UNKEYWORD k",
        "And(Text=t,To=u,Unanswered,Undeleted,Undraft,Unflagged,Unkeyword=k)")]
    [InlineData("a SEARCH CHARSET UTF-8 SUBJECT |Caffè|", "Subject=Caffè")]
    [InlineData("a SEARCH charset US-ASCII ALL", "All")]
    public void Search_keys(string line, string expected) => Assert.Equal(expected, Show(Command(line).Search!));

    [Theory]
    [InlineData("a SEARCH")]
    [InlineData("a SEARCH ()")]
    [InlineData("a SEARCH OR ALL")]
    [InlineData("a SEARCH NOT")]
    [InlineData("a SEARCH SINCE yesterday")]
    [InlineData("a SEARCH SINCE 32-Jan-2026")]
    [InlineData("a SEARCH LARGER x")]
    [InlineData("a SEARCH (ALL")]
    [InlineData("a SEARCH MODSEQ 1")]
    [InlineData("a SEARCH HEADER \"a b\" x")]
    public void Broken_searches_are_refused(string line) => Assert.Equal(ImapParseError.Syntax, Error(line));

    [Fact]
    public void An_unsupported_charset_is_named() => Assert.Equal(ImapParseError.BadCharset, Error("a SEARCH CHARSET KOI8-R ALL"));

    [Fact]
    public void Search_nesting_and_size_are_bounded()
    {
        string Nested(int depth) => "a SEARCH " + string.Concat(Enumerable.Repeat("NOT ", depth - 1)) + "ALL";
        Assert.Equal(ImapParseError.None, Error(Nested(20)));
        Assert.Equal(ImapParseError.Syntax, Error(Nested(21)));
        Assert.Equal(ImapParseError.Syntax, Error("a SEARCH " + new string('(', 21) + "ALL" + new string(')', 21)));
        Assert.Equal(ImapParseError.Syntax, Error("a SEARCH " + string.Join(' ', Enumerable.Repeat("ALL", 1001))));
        Assert.Equal(ImapParseError.Syntax, Error("a SEARCH " + new string('(', 60_000)));
    }

    [Fact]
    public void Append_arguments_end_at_the_message_literal()
    {
        var command = ImapCommandParser.ParseAppend(Parts("a APPEND Sent (\\Seen Work) \" 5-Feb-2026 10:20:30 +0100\" "))!;
        Assert.Equal((ImapVerb.Append, "Sent"), (command.Verb, command.Mailbox));
        Assert.Equal(MessageFlags.Seen, command.Append!.Flags);
        Assert.Equal(["Work"], command.Append.Keywords);
        Assert.Equal(new DateTimeOffset(2026, 2, 5, 10, 20, 30, TimeSpan.FromHours(1)), command.Append.InternalDate);
        Assert.Null(ImapCommandParser.ParseAppend(Parts("a APPEND INBOX "))!.Append!.InternalDate);
        Assert.Equal("Old mail", ImapCommandParser.ParseAppend(Parts("a APPEND |Old mail| "))!.Mailbox);
        // Here the literal to come is the mailbox name, or the command is not an APPEND.
        foreach (var text in new[] { "a APPEND ", "a LOGIN anna ", "a APPEND INBOX extra ", "a APPEND INBOX (\\Seen ",
            "a APPEND INBOX \"31-Feb-2026 10:00:00 +0000\" " })
            Assert.Null(ImapCommandParser.ParseAppend(Parts(text)));
    }

    [Theory]
    [InlineData("a LOGIN anna {12}", 13, 12, false)]
    [InlineData("a APPEND x {3+}", 11, 3, true)]
    [InlineData("{0}", 0, 0, false)]
    [InlineData("x {99999999999999999999+}", 2, long.MaxValue, true)]
    public void A_trailing_literal_marker_is_found(string line, int start, long size, bool nonSync) =>
        Assert.Equal(new ImapLiteralMarker(start, size, nonSync), ImapCommandParser.FindLiteral(Encoding.ASCII.GetBytes(line)));

    [Theory]
    [InlineData("a NOOP")]
    [InlineData("a {}")]
    [InlineData("a {+}")]
    [InlineData("a {1x}")]
    [InlineData("a {-1}")]
    [InlineData("a {1} ")]
    [InlineData("a 1}")]
    public void Other_braces_are_not_a_literal(string line) =>
        Assert.Null(ImapCommandParser.FindLiteral(Encoding.ASCII.GetBytes(line)));
}
