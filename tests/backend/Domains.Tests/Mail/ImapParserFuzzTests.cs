using System.Text;
using Rystem.CommunicationServices.Domains.Mail.Imap;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Seeded random and mutated input: the failing case is reproduced by its seed.</summary>
public sealed class ImapParserFuzzTests
{
    private static readonly byte[] Interesting = "\r\n\0 (){}+*%\"\\[]<>.:,&-=abz09\u00ff"u8.ToArray();

    private static readonly string[] Corpus =
    [
        "a1 LOGIN anna@mail.test \"pa ss\"", "a2 AUTHENTICATE PLAIN AGEAYg==", "a3 SELECT \"Caff&AOg-\"",
        "a4 LIST \"\" *", "a5 STATUS INBOX (MESSAGES UNSEEN)", "a6 UID FETCH 1:* (FLAGS BODY.PEEK[HEADER.FIELDS (DATE)]<0.9>)",
        "a7 STORE 1,2 +FLAGS.SILENT (\\Seen $x)", "a8 SEARCH CHARSET UTF-8 OR FROM a (NOT SEEN SINCE 1-Jan-2026) UID 1:9",
        "a9 UID MOVE 1 Trash", "b1 ID (\"name\" \"x\")", "b2 APPEND INBOX (\\Seen) \"25-Dec-2026 10:00:00 +0000\" ",
        "b3 RENAME {3}", "b4 FETCH 1 (ENVELOPE BODYSTRUCTURE BODY[1.2.3.MIME])", "b5 UID EXPUNGE 4:*"
    ];

    private static byte[] Make(Random random)
    {
        if (random.Next(3) == 0)
        {
            var noise = new byte[random.Next(0, 2000)];
            for (var i = 0; i < noise.Length; i++)
                noise[i] = random.Next(4) == 0 ? (byte)random.Next(256) : Interesting[random.Next(Interesting.Length)];
            return noise;
        }
        var data = Encoding.UTF8.GetBytes(Corpus[random.Next(Corpus.Length)]).ToList();
        for (var changes = random.Next(1, 8); changes > 0; changes--)
        {
            var at = random.Next(data.Count + 1);
            switch (random.Next(3))
            {
                case 0: data.Insert(at, Interesting[random.Next(Interesting.Length)]); break;
                case 1 when at < data.Count: data.RemoveAt(at); break;
                default: data.InsertRange(at, Encoding.UTF8.GetBytes(Corpus[random.Next(Corpus.Length)])); break;
            }
        }
        return data.ToArray();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void No_input_makes_the_command_parser_throw(int seed)
    {
        var random = new Random(seed);
        var parsedSome = 0;
        for (var i = 0; i < 30_000; i++)
        {
            var parts = Enumerable.Range(0, random.Next(4) == 0 ? random.Next(2, 4) : 1)
                .Select(x => new ImapPart(Make(random), x % 2 == 1)).ToArray();
            var parsed = ImapCommandParser.Parse(parts);
            Assert.Equal(parsed.Error == ImapParseError.None, parsed.Command is not null);
            Assert.True(parsed.Tag is null || parsed.Tag.All(c => c is > ' ' and < '\x7f' and not '+'));
            if (parsed.Command is not null) parsedSome++;
            ImapCommandParser.ParseAppend(parts);
            ImapCommandParser.FindLiteral(parts[0].Data.Span);
            var text = Encoding.UTF8.GetString(parts[0].Data.Span);
            if (ImapUtf7.Decode(text) is { } name) Assert.Equal(text, ImapUtf7.Encode(name));
            ImapMailboxPattern.Matches(text, "a/b");
        }
        // The corpus keeps enough of the input meaningful to reach deep into the parser.
        Assert.True(parsedSome > 300, parsedSome.ToString());
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public async Task No_input_makes_the_MIME_scanner_throw(int seed)
    {
        var random = new Random(seed);
        string[] lines =
        [
            "Content-Type: multipart/mixed; boundary=a", "Content-Type: message/rfc822", "--a", "--a--", "", "",
            "Content-Type: multipart/digest; boundary=\"b\"", "--b", "Subject: x", " folded", "text", "--", ":", "a: (((\"",
        ];
        for (var i = 0; i < 3000; i++)
        {
            var text = new StringBuilder();
            for (var line = random.Next(40); line > 0; line--)
                text.Append(lines[random.Next(lines.Length)]).Append(random.Next(8) == 0 ? "\n" : "\r\n");
            var bytes = Encoding.UTF8.GetBytes(text.ToString());
            var root = await MimeLayout.ReadAsync(new MemoryStream(bytes), CancellationToken.None);
            Assert.InRange(root.BodyEnd, root.BodyStart, bytes.Length);
            root.Find([1, 1]);
            MimeLayout.FilterHeader(bytes, ["Subject"], random.Next(2) == 0);
        }
    }
}
