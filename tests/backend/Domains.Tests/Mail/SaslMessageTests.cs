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
            if (SaslBearer.ParseOAuthBearer(bytes) is { } bearer) Assert.NotEmpty(bearer.User);
            if (SaslBearer.ParseXOAuth2(bytes) is { } xoauth) Assert.NotEmpty(xoauth.User);
            // Random bytes rarely reach past the first check, so also damage a well formed message.
            var damaged = Encoding.UTF8.GetBytes("n,a=anna@mail.test,\u0001host=h\u0001auth=Bearer " + Token + "\u0001\u0001");
            damaged[random.Next(damaged.Length)] = (byte)random.Next(0, 256);
            _ = SaslBearer.ParseOAuthBearer(damaged[..random.Next(damaged.Length + 1)]);
            var other = Encoding.UTF8.GetBytes("user=anna@mail.test\u0001auth=Bearer " + Token + "\u0001\u0001");
            other[random.Next(other.Length)] = (byte)random.Next(0, 256);
            _ = SaslBearer.ParseXOAuth2(other[..random.Next(other.Length + 1)]);
        }
    }

    private static SaslCredentials? Bearer(string message) => SaslBearer.ParseOAuthBearer(Encoding.UTF8.GetBytes(message));
    private static SaslCredentials? Xoauth(string message) => SaslBearer.ParseXOAuth2(Encoding.UTF8.GetBytes(message));
    private const string Token = "eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJhIn0.c2lnbmF0dXJl-_~+/==";

    [Theory]
    [InlineData("n,a=anna@mail.test,\u0001auth=Bearer {0}\u0001\u0001")]
    [InlineData("y,a=anna@mail.test,\u0001host=imap.platform.test\u0001port=993\u0001auth=bearer {0}\u0001\u0001")]
    public void OAuthBearer_names_the_user_and_the_token(string message)
    {
        var parsed = Bearer(string.Format(message, Token));

        Assert.NotNull(parsed);
        Assert.Equal("anna@mail.test", parsed.User);
        Assert.Equal(Token, parsed.Secret);
        Assert.DoesNotContain(Token, parsed.ToString());
    }

    [Fact]
    public void OAuthBearer_reads_an_escaped_user_name()
        => Assert.Equal("a,b=c@mail.test", Bearer($"n,a=a=2Cb=3Dc@mail.test,\u0001auth=Bearer {Token}\u0001\u0001")?.User);

    [Theory]
    [InlineData("user=anna@mail.test\u0001auth=Bearer {0}\u0001\u0001")]
    public void XOAuth2_names_the_user_and_the_token(string message)
    {
        var parsed = Xoauth(string.Format(message, Token));

        Assert.NotNull(parsed);
        Assert.Equal(("anna@mail.test", Token), (parsed.User, parsed.Secret));
    }

    [Theory]
    [InlineData("n,,\u0001auth=Bearer x.y.z\u0001\u0001")]
    [InlineData("p=tls-unique,a=anna@mail.test,\u0001auth=Bearer x.y.z\u0001\u0001")]
    [InlineData("n,a=anna@mail.test,\u0001auth=Basic x\u0001\u0001")]
    [InlineData("n,a=anna@mail.test,\u0001auth=Bearer \u0001\u0001")]
    [InlineData("n,a=anna@mail.test,\u0001auth=Bearer x y\u0001\u0001")]
    [InlineData("n,a=anna@mail.test,\u0001auth=Bearer x.y.z\u0001")]
    [InlineData("n,a=anna@mail.test,\u0001auth=Bearer x.y.z\u0001auth=Bearer a.b.c\u0001\u0001")]
    [InlineData("n,a=anna=ZZ@mail.test,\u0001auth=Bearer x.y.z\u0001\u0001")]
    [InlineData("n,a=an\r\nna@mail.test,\u0001auth=Bearer x.y.z\u0001\u0001")]
    [InlineData("")]
    public void OAuthBearer_refuses_anything_else(string message) => Assert.Null(Bearer(message));

    [Theory]
    [InlineData("user=\u0001auth=Bearer x.y.z\u0001\u0001")]
    [InlineData("auth=Bearer x.y.z\u0001\u0001")]
    [InlineData("user=anna@mail.test\u0001auth=Bearer x.y.z\u0001")]
    [InlineData("user=anna@mail.test\u0001auth=Bearer x.y.z\u0001user=bob@mail.test\u0001\u0001")]
    [InlineData("user=anna@mail.test\u0001auth=Bearer x<y\u0001\u0001")]
    public void XOAuth2_refuses_anything_else(string message) => Assert.Null(Xoauth(message));

    [Fact]
    public void Bearer_messages_are_bounded()
    {
        Assert.NotNull(Xoauth($"user=anna@mail.test\u0001auth=Bearer {new string('a', 8192)}\u0001\u0001"));
        Assert.Null(Xoauth($"user=anna@mail.test\u0001auth=Bearer {new string('a', 8193)}\u0001\u0001"));
        Assert.Null(Xoauth($"user={new string('a', 321)}\u0001auth=Bearer x.y.z\u0001\u0001"));
        Assert.Null(SaslBearer.ParseXOAuth2([.. "user="u8, 0xff, 1, .. "auth=Bearer x"u8, 1, 1]));
    }
}
