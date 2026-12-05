using Rystem.CommunicationServices.Domains.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class DomainNameTests
{
    [Theory]
    [InlineData(" Example.COM. ", "example.com")]
    [InlineData("bücher.example", "xn--bcher-kva.example")]
    [InlineData("sub.example.com", "sub.example.com")]
    public void Normalizes_dns_names(string input, string expected) =>
        Assert.Equal(expected, DomainName.Normalize(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://example.com")]
    [InlineData("example.com/path")]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    [InlineData("*.example.com")]
    [InlineData("bad_label.example")]
    [InlineData("example..com")]
    [InlineData("-bad.example")]
    public void Rejects_invalid_dns_names(string? input) => Assert.Null(DomainName.Normalize(input));
}
