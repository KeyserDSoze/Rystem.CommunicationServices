using Rystem.CommunicationServices.Domains.Mail.Mailboxes;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class MailboxNamingTests
{
    [Theory]
    [InlineData("Projects", "Projects")]
    [InlineData("inbox", "INBOX")]
    [InlineData("Inbox/Clients", "INBOX/Clients")]
    [InlineData("Caffe\u0301", "Caff\u00e9")]
    [InlineData("a/b/c/d/e/f/g/h/i/j", "a/b/c/d/e/f/g/h/i/j")]
    public void Folder_names_are_normalized(string value, string expected) => Assert.Equal(expected, FolderName.Normalize(value));

    [Theory]
    [InlineData("")]
    [InlineData("/a")]
    [InlineData("a/")]
    [InlineData("a//b")]
    [InlineData("a/b/c/d/e/f/g/h/i/j/k")]
    [InlineData("a\r\nb")]
    [InlineData("a\tb")]
    [InlineData("a\u2028b")]
    [InlineData("a*b")]
    [InlineData("a%b")]
    [InlineData(" a")]
    [InlineData("a /b")]
    public void Hostile_folder_names_are_refused(string value) => Assert.Null(FolderName.Normalize(value));

    // Attribute arguments cannot carry an unpaired surrogate.
    [Fact]
    public void Unpaired_surrogates_are_refused() => Assert.Null(FolderName.Normalize("a" + (char)0xd800));

    [Fact]
    public void A_name_has_at_most_255_octets()
    {
        Assert.NotNull(FolderName.Normalize(new string('a', 255)));
        Assert.Null(FolderName.Normalize(new string('a', 256)));
        Assert.Null(FolderName.Normalize(new string('\u00e9', 128)));
    }

    [Fact]
    public void Keywords_are_bounded_atoms()
    {
        Assert.Equal(new[] { "$Forwarded", "Work" }, Keywords.Normalize(["$Forwarded", "Work", "work"])!);
        Assert.Null(Keywords.Normalize(["two words"]));
        Assert.Null(Keywords.Normalize(["\\Seen"]));
        Assert.Null(Keywords.Normalize(["a(b"]));
        Assert.Null(Keywords.Normalize([new string('a', 65)]));
        Assert.Null(Keywords.Normalize(Enumerable.Range(0, 33).Select(x => "k" + x)));
        Assert.Equal(31, (int)MessageFlags.All);
    }

    [Theory]
    [InlineData("1", 1L, true)]
    [InlineData("1,3:5", 4L, true)]
    [InlineData("1,3:5", 2L, false)]
    [InlineData("5:3", 4L, true)]
    [InlineData("7:*", 100L, true)]
    [InlineData("*", 100L, true)]
    [InlineData("*", 99L, false)]
    public void Uid_sets_match_ranges(string text, long uid, bool expected) =>
        Assert.Equal(expected, UidSet.Parse(text)!.Contains(uid, 100));

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("1,")]
    [InlineData("a")]
    [InlineData("1:2:3")]
    [InlineData("4294967296")]
    [InlineData("-1")]
    public void Malformed_uid_sets_are_refused(string text) => Assert.Null(UidSet.Parse(text));

    [Fact]
    public void Uid_sets_are_bounded() => Assert.Null(UidSet.Parse(string.Join(',', Enumerable.Range(1, 1001))));

    [Theory]
    [InlineData(0, 0, 100, 1, 100, 1, true)]
    [InlineData(1, 0, 100, 1, 100, 1, false)]
    [InlineData(0, 1, 1, 1, 100, 1, false)]
    [InlineData(long.MaxValue, 0, long.MaxValue, 1, long.MaxValue, 10, false)]
    [InlineData(1, long.MaxValue, 1, 1, 100, long.MaxValue, false)]
    public void Quota_counts_bytes_and_messages_without_overflow(long used, long count, long bytes, long messages,
        long limitBytes, long limitCount, bool fits) =>
        Assert.Equal(fits, Quota.Fits(used, count, bytes, messages, limitBytes, limitCount));

    [Theory]
    [InlineData(0, 0, 10, 10, 1, true)]
    [InlineData(5, 0, 6, 10, 1, false)]
    [InlineData(0, 1, 1, 10, 1, false)]
    [InlineData(long.MaxValue - 1, 0, long.MaxValue, long.MaxValue, 1, false)]
    public void Quota_arithmetic_does_not_overflow(long used, long count, long add, long limitBytes, long limitCount, bool fits) =>
        Assert.Equal(fits, Quota.Fits(used, count, add, 1, limitBytes, limitCount));
}
