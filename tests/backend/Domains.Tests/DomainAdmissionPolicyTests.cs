using Rystem.CommunicationServices.Domains.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class DomainAdmissionPolicyTests
{
    [Theory]
    [InlineData("co.uk", false)]
    [InlineData("mail.example.co.uk", true)]
    [InlineData("blogspot.com", false)]
    [InlineData("tenant.blogspot.com", true)]
    [InlineData("a.ck", false)]
    [InlineData("www.ck", true)]
    [InlineData("b.a.ck", true)]
    [InlineData("bücher.de", true)]
    [InlineData("xn--bcher-kva.de", true)]
    [InlineData("tenant.github.io", true)]
    [InlineData("github.io", false)]
    [InlineData("host.onion", false)]
    [InlineData("home.arpa", false)]
    [InlineData("host.local", false)]
    [InlineData("host.internal", false)]
    [InlineData("host.test", false)]
    [InlineData("host.example", false)]
    [InlineData("example.com", false)]
    [InlineData("mail.example.org", false)]
    [InlineData("host.unknownsuffix", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("https://domain.de", false)]
    [InlineData(null, false)]
    public void Strict_policy_respects_registrable_boundaries(string? input, bool expected) =>
        Assert.Equal(expected, new DomainAdmissionPolicy().IsAllowed(input));

    [Theory]
    [InlineData("fixture.test", true)]
    [InlineData("fixture.example", true)]
    [InlineData("fixture.local", false)]
    [InlineData("co.uk", false)]
    public void Test_mode_only_allows_reserved_fixture_roots(string input, bool expected) =>
        Assert.Equal(expected, new DomainAdmissionPolicy(true).IsAllowed(input));
}
