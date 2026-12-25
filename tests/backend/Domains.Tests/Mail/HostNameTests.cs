using Rystem.CommunicationServices.Domains.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class HostNameTests
{
    [Theory]
    [InlineData("Mx.Example.COM.", "mx.example.com")]
    [InlineData("_spf.mail.example.test", "_spf.mail.example.test")]
    [InlineData("xn--caf-dma.example", "xn--caf-dma.example")]
    [InlineData(" bounce.example.com ", "bounce.example.com")]
    public void A_name_is_lower_case_without_a_trailing_dot(string value, string expected) =>
        Assert.Equal(expected, HostName.Normalize(value));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("localhost")]
    [InlineData("1.2.3.4")]
    [InlineData("::1")]
    [InlineData("a b.example")]
    [InlineData("-a.example")]
    [InlineData("a-.example")]
    [InlineData("a..example")]
    [InlineData("é.example")]
    [InlineData("mail.example.com/path")]
    public void Anything_else_is_not_a_name(string? value) => Assert.Null(HostName.Normalize(value));

    [Fact]
    public void Length_is_bounded()
    {
        Assert.Null(HostName.Normalize(new string('a', 64) + ".example"));
        Assert.Null(HostName.Normalize(string.Join('.', Enumerable.Repeat(new string('a', 60), 5))));
    }
}
