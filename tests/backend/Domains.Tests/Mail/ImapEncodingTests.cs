using System.Text;
using Rystem.CommunicationServices.Domains.Mail.Imap;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class ImapEncodingTests
{
    [Theory]
    [InlineData("INBOX", "INBOX")]
    [InlineData("A & B", "A &- B")]
    [InlineData("Caffè", "Caff&AOg-")]
    [InlineData("~peter/mail/台北/日本語", "~peter/mail/&U,BTFw-/&ZeVnLIqe-")]
    [InlineData("😀&è", "&2D3eAA-&-&AOg-")]
    public void Mailbox_names_use_modified_utf7(string name, string encoded)
    {
        Assert.Equal(encoded, ImapUtf7.Encode(name));
        Assert.Equal(name, ImapUtf7.Decode(encoded));
    }

    [Theory]
    [InlineData("Caff&AOg")]
    [InlineData("Caff&")]
    [InlineData("&AOg-&AOg-")]
    [InlineData("&AEE-")]
    [InlineData("&AOh-")]
    [InlineData("&A-")]
    [InlineData("&2AA-")]
    [InlineData("&3AA-")]
    [InlineData("&AO/-")]
    [InlineData("Caffè")]
    [InlineData("a\r\nb")]
    [InlineData("a\0")]
    public void Malformed_modified_utf7_is_refused(string encoded) => Assert.Null(ImapUtf7.Decode(encoded));

    private static string Text(ImapResponse response) => Encoding.UTF8.GetString(response.ToArray());

    [Theory]
    [InlineData(null, "NIL")]
    [InlineData("", "\"\"")]
    [InlineData("Hello world (x) {y} % *", "\"Hello world (x) {y} % *\"")]
    [InlineData("say \"hi\"", "{8}\r\nsay \"hi\"")]
    [InlineData("back\\slash", "{10}\r\nback\\slash")]
    [InlineData("a\r\n* BYE evil\r\n", "{15}\r\na\r\n* BYE evil\r\n")]
    [InlineData("caffè", "{6}\r\ncaffè")]
    [InlineData("nul\0l", "{5}\r\nnul l")]
    [InlineData("tab\t", "{4}\r\ntab\t")]
    public void Strings_are_quoted_only_when_nothing_in_them_could_break_out(string? value, string expected) =>
        Assert.Equal(expected, Text(new ImapResponse().String(value)));

    [Fact]
    public void Long_strings_become_literals()
    {
        var value = new string('a', 2000);
        Assert.Equal("{2000}\r\n" + value, Text(new ImapResponse().String(value)));
    }

    [Fact]
    public void A_response_is_built_from_syntax_strings_and_names()
    {
        var response = new ImapResponse().Raw("* LIST () \"/\" ").Mailbox("Caffè & \"co\"").End();
        Assert.Equal("* LIST () \"/\" {17}\r\nCaff&AOg- &- \"co\"\r\n", Text(response));
        Assert.Equal(response.ToArray().Length, response.Length);
        response.Clear();
        Assert.Equal(0, response.Length);
        Assert.Equal("{2}\r\n\u00ff ", Encoding.Latin1.GetString(new ImapResponse().Bytes([0xff, 0]).ToArray()));
    }

    [Theory]
    [InlineData("a\rb")]
    [InlineData("a\nb")]
    [InlineData("a\0b")]
    [InlineData("é")]
    public void Protocol_syntax_refuses_what_could_end_a_line(string text) =>
        Assert.Throws<ArgumentException>(() => new ImapResponse().Raw(text));

    [Theory]
    [InlineData("*", "a/b/c", true)]
    [InlineData("%", "a/b", false)]
    [InlineData("%", "ab", true)]
    [InlineData("a/%", "a/b", true)]
    [InlineData("a/%", "a/b/c", false)]
    [InlineData("a/*", "a/b/c", true)]
    [InlineData("a*c", "a/b/c", true)]
    [InlineData("a%c", "a/b/c", false)]
    [InlineData("Sent", "Sent", true)]
    [InlineData("sent", "Sent", false)]
    [InlineData("inbox", "INBOX", true)]
    [InlineData("InBoX/*", "INBOX/x", true)]
    [InlineData("Shared/%/INBOX", "Shared/info@mail.test/INBOX", true)]
    public void List_patterns(string pattern, string name, bool matches) =>
        Assert.Equal(matches, ImapMailboxPattern.Matches(pattern, name));

    [Fact]
    public void A_hostile_pattern_costs_little()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(ImapMailboxPattern.Matches(string.Concat(Enumerable.Repeat("*a", 500)) + "b", new string('a', 255)));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Internal_dates_are_fixed_width()
    {
        Assert.Equal("05-Feb-2026 09:08:07 +0000", ImapDates.Format(new DateTimeOffset(2026, 2, 5, 9, 8, 7, TimeSpan.Zero)));
        Assert.Equal("25-Dec-2026 10:00:00 -0330",
            ImapDates.Format(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.FromMinutes(-210))));
    }
}

public sealed class ImapSetTests
{
    [Fact]
    public void Identifiers_are_written_as_the_shortest_set()
    {
        Assert.Equal("1:3,5,7:8", ImapSets.Format([1, 2, 3, 5, 7, 8]));
        Assert.Equal("4", ImapSets.Format([4]));
        // The order of a COPYUID set is the order of the copy.
        Assert.Equal("9,3:4,1", ImapSets.Format([9, 3, 4, 1]));
    }

    [Fact]
    public void Large_selections_are_cut_into_sets_within_the_store_bounds()
    {
        var odd = Enumerable.Range(0, 12_000).Select(x => (long)x * 2 + 1).ToArray();
        var sets = ImapSets.Split(odd).ToArray();
        Assert.Equal(12, sets.Length);
        Assert.Equal(odd, sets.SelectMany(x => x.Ranges(uint.MaxValue)).Select(x => x.Low));
        Assert.All(sets, x => Assert.InRange(x.Ranges(1).Count(), 1, 1000));
        var all = Assert.Single(ImapSets.Split(Enumerable.Range(1, 5000).Select(x => (long)x).ToArray()));
        Assert.Equal([(1L, 5000L)], all.Ranges(uint.MaxValue));
        Assert.Empty(ImapSets.Split([]));
    }
}
