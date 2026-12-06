using Rystem.CommunicationServices.Domains.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class PublicationDiagnosticsTests
{
    [Theory]
    [InlineData("v=spf1 -all", "present")]
    [InlineData("V=SPF1", "present")]
    [InlineData("v=spf10 -all", "missing")]
    [InlineData("other v=spf1", "missing")]
    [InlineData("v=spf1x", "missing")]
    public void Spf_version_boundary(string txt, string expected) =>
        Assert.Equal(expected, PublicationDiagnostics.Spf([txt]).Status);

    [Fact]
    public void Spf_distinguishes_multiple_missing_and_unavailable()
    {
        Assert.Equal("multiple", PublicationDiagnostics.Spf(["v=spf1 -all", "v=spf1 ~all"]).Status);
        Assert.Equal("missing", PublicationDiagnostics.Spf([]).Status);
        Assert.Equal("unavailable", PublicationDiagnostics.Spf(null).Status);
    }

    [Theory]
    [InlineData("v=DMARC1; p=reject; adkim=s; aspf=s; t=y", "present", "reject")]
    [InlineData("v = DMARC1; p=none;", "present", "none")]
    [InlineData("v=DMARC1; rua=mailto:reports@example.net", "present", null)]
    [InlineData("v=DMARC1; p=invalid", "malformed", null)]
    [InlineData("v=DMARC1; p=none; p=reject", "malformed", null)]
    [InlineData("v=DMARC1; adkim=x", "malformed", null)]
    [InlineData("v=DMARC1; t=x", "malformed", null)]
    [InlineData("v=DMARC1; p=reject; bad", "malformed", null)]
    [InlineData("p=reject; v=DMARC1", "missing", null)]
    [InlineData("v=dmarc1; p=reject", "missing", null)]
    public void Dmarc_local_summary(string txt, string expected, string? policy)
    {
        var result = PublicationDiagnostics.Dmarc([txt]);
        Assert.Equal(expected, result.Status);
        Assert.Equal(policy, result.Policy);
    }

    [Fact]
    public void Dmarc_distinguishes_multiple_missing_and_unavailable()
    {
        Assert.Equal("multiple", PublicationDiagnostics.Dmarc(["v=DMARC1; p=none", "v=DMARC1; p=reject"]).Status);
        Assert.Equal("missing", PublicationDiagnostics.Dmarc([]).Status);
        Assert.Equal("unavailable", PublicationDiagnostics.Dmarc(null).Status);
        var result = PublicationDiagnostics.Dmarc(["v=DMARC1; p=none"]);
        Assert.Equal("r", result.DkimAlignment);
        Assert.Equal("r", result.SpfAlignment);
        Assert.Equal("n", result.TestMode);
    }
}
