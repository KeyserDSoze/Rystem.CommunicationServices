using System.Text;
using Rystem.CommunicationServices.Domains.Mail.Authentication;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class SaslMessageTests
{
    private static SaslCredentials? Plain(string message) => SaslPlain.Parse(Encoding.UTF8.GetBytes(message));

    [Theory]
    [InlineData("\0user@example.com\0secret")]
    [InlineData("user@example.com\0user@example.com\0secret")]
    public void Plain_names_the_user_and_the_secret(string message)
    {
        var parsed = Plain(message);

        Assert.NotNull(parsed);
        Assert.Equal("user@example.com", parsed.User);
        Assert.Equal("secret", parsed.Secret);
        Assert.DoesNotContain("secret", parsed.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("user\0secret")]
    [InlineData("\0\0secret")]
    [InlineData("\0user\0")]
    [InlineData("\0user\0secret\0more")]
    [InlineData("other@example.com\0user@example.com\0secret")]
    [InlineData("\0us\r\ner\0secret")]
    public void Plain_refuses_anything_else_including_acting_for_another_user(string message) => Assert.Null(Plain(message));

    [Fact]
    public void Plain_refuses_oversized_parts_and_bytes_that_are_not_utf8()
    {
        Assert.Null(Plain("\0" + new string('a', 256) + "\0secret"));
        Assert.Null(Plain("\0user\0" + new string('a', 256)));
        Assert.Null(SaslPlain.Parse([0, 0xff, 0xfe, 0, 1]));
    }

    [Fact]
    public void Base64_is_strict_and_bounded()
    {
        Assert.Equal("hello", Encoding.ASCII.GetString(SaslText.Decode("aGVsbG8=", 100)!));
        Assert.Empty(SaslText.Decode("=", 100)!);
        Assert.Null(SaslText.Decode("aGVs bG8=", 100));
        Assert.Null(SaslText.Decode("aGVsbG8", 100));
        Assert.Null(SaslText.Decode("*", 100));
        Assert.Null(SaslText.Decode("", 100));
        Assert.Null(SaslText.Decode(Convert.ToBase64String(new byte[101]), 100));
    }

    [Fact]
    public void Random_messages_never_throw()
    {
        var random = new Random(9001);
        for (var i = 0; i < 20_000; i++)
        {
            var bytes = new byte[random.Next(0, 64)];
            random.NextBytes(bytes);
            for (var j = 0; j < bytes.Length; j += 3) bytes[j] = (byte)random.Next(0, 3);
            var parsed = SaslPlain.Parse(bytes);
            if (parsed is not null) Assert.NotEmpty(parsed.User);
            _ = SaslText.Decode(Encoding.Latin1.GetString(bytes), 32);
        }
    }
}
