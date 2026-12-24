using System.Text;
using Rystem.CommunicationServices.Domains.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class SenderDisplayNameTests
{
    [Theory]
    [InlineData("Acme Billing", "Acme Billing")]
    [InlineData("  Acme Billing \u00a0", "Acme Billing")]
    [InlineData("Caffe\u0300", "Caff\u00e8")]
    [InlineData("Acme, Inc. (\"Billing\") \\ = ?=", "Acme, Inc. (\"Billing\") \\ = ?=")]
    [InlineData("two  spaces", "two  spaces")]
    [InlineData("👩\u200d💻 Support", "👩\u200d💻 Support")]
    public void Valid_names_are_trimmed_and_normalized_to_nfc(string value, string expected)
        => Assert.Equal(expected, SenderDisplayName.Normalize(value));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Acme\tBilling")]
    [InlineData("Acme\r\nBcc: hidden")]
    [InlineData("Acme\n")]
    [InlineData("Acme\u0000")]
    [InlineData("Acme\u007f")]
    [InlineData("Acme\u0085")]
    [InlineData("Acme\u2028Billing")]
    [InlineData("Acme\u2029")]
    [InlineData("billing@example.net")]
    [InlineData("Acme <billing")]
    [InlineData("Acme>")]
    // Encoded-word syntax would be decoded by recipients into text that was never checked.
    [InlineData("=?utf-8?b?YUBiLmM=?=")]
    [InlineData("Acme =?utf-8?q?=40?=")]
    public void Controls_separators_address_syntax_and_encoded_words_are_rejected(string? value)
        => Assert.Null(SenderDisplayName.Normalize(value));

    [Theory]
    [InlineData(0x061C)]
    [InlineData(0x200E)]
    [InlineData(0x200F)]
    [InlineData(0x202A)]
    [InlineData(0x202B)]
    [InlineData(0x202C)]
    [InlineData(0x202D)]
    [InlineData(0x202E)]
    [InlineData(0x2066)]
    [InlineData(0x2067)]
    [InlineData(0x2068)]
    [InlineData(0x2069)]
    public void Bidirectional_controls_are_rejected(int control)
        => Assert.Null(SenderDisplayName.Normalize("Acme" + (char)control + "Billing"));

    [Fact]
    public void Unpaired_surrogates_are_rejected()
    {
        // Attribute arguments cannot carry invalid UTF-16.
        Assert.Null(SenderDisplayName.Normalize("Acme" + (char)0xD800));
        Assert.Null(SenderDisplayName.Normalize((char)0xDC00 + "Acme"));
    }

    [Fact]
    public void Length_is_bounded_in_characters_and_utf8_bytes()
    {
        static string Repeat(string value, int count) => string.Concat(Enumerable.Repeat(value, count));
        Assert.NotNull(SenderDisplayName.Normalize(new string('a', 100)));
        Assert.Null(SenderDisplayName.Normalize(new string('a', 101)));
        // Four UTF-8 bytes and one character each.
        Assert.NotNull(SenderDisplayName.Normalize(Repeat("😀", 50)));
        Assert.Null(SenderDisplayName.Normalize(Repeat("😀", 51)));
        Assert.NotNull(SenderDisplayName.Normalize(Repeat("é", 100)));
        Assert.Equal(198, Encoding.UTF8.GetByteCount(SenderDisplayName.Normalize(Repeat("日", 66))!));
        Assert.Null(SenderDisplayName.Normalize(Repeat("日", 67)));
    }
}
