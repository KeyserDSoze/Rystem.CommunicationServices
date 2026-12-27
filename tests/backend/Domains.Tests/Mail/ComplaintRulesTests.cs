using Rystem.CommunicationServices.Domains.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Where complaint reports arrive and whose signature counts (002-FR-052).</summary>
public sealed class ComplaintRulesTests
{
    [Theory]
    [InlineData("fbl@mx.platform.test", "mx.platform.test")]
    [InlineData("FBL@MX.Platform.TEST", "mx.platform.test")]
    [InlineData("fbl@bounce.mail.test", "bounce.mail.test")]
    [InlineData("fbl2@mx.platform.test", null)]
    [InlineData("abuse@mx.platform.test", null)]
    [InlineData("fbl+x@mx.platform.test", null)]
    [InlineData("\"fbl\"@mx.platform.test", null)]
    [InlineData("fbl@mx.platform.test.", null)]
    [InlineData("fbl@platform", null)]
    [InlineData("fbl@[192.0.2.1]", null)]
    [InlineData("a@fbl@mx.platform.test", null)]
    [InlineData("fbl", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Only_fbl_at_a_host_name_is_the_complaint_address(string? address, string? host)
    {
        Assert.Equal(host is not null, ComplaintAddress.TryRead(address, out var read));
        Assert.Equal(host ?? "", read);
    }

    [Theory]
    [InlineData("fbl@mx.platform.test", "mx.platform.test", true)]
    [InlineData("FBL@MX.Platform.Test", "mx.platform.test", true)]
    [InlineData("reports@operator.test", "mx.platform.test", true)]
    [InlineData("Reports@Operator.TEST", null, true)]
    [InlineData("fbl@mx.other.test", "mx.platform.test", false)]
    [InlineData("fbl@mx.platform.test", null, false)]
    [InlineData("other@operator.test", "mx.platform.test", false)]
    [InlineData("b+0123456789abcdef0123456789abcdef@bounce.mail.test", "mx.platform.test", false)]
    [InlineData(null, "mx.platform.test", false)]
    public void A_report_is_for_the_platform_at_its_fbl_or_at_a_listed_address(string? addressee, string? bounceHost,
        bool expected) =>
        Assert.Equal(expected, ComplaintAddress.IsDestination(addressee, bounceHost, ["reports@operator.test"]));

    [Theory]
    [InlineData("arf.mail.yahoo.com", "arf.mail.yahoo.com")]
    [InlineData("  ARF.Mail.Yahoo.COM  ", "arf.mail.yahoo.com")]
    [InlineData("hotmail.com staff@hotmail.com", "hotmail.com staff@hotmail.com")]
    [InlineData("Outlook.com\tStaff@Hotmail.com", "outlook.com staff@hotmail.com")]
    [InlineData("localhost", null)]
    [InlineData("192.0.2.1", null)]
    [InlineData("*.yahoo.com", null)]
    [InlineData("yahoo.com staff", null)]
    [InlineData("yahoo.com staff@", null)]
    [InlineData("yahoo.com a@yahoo.com b@yahoo.com", null)]
    [InlineData("staff@hotmail.com", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void A_provider_is_a_signing_domain_and_optionally_the_only_author(string? line, string? expected) =>
        Assert.Equal(expected, FeedbackProvider.Parse(line)?.ToString());

    [Fact]
    public void A_provider_matches_its_domain_exactly_and_its_author_when_one_is_given()
    {
        var any = FeedbackProvider.Parse("yahoo.com")!;
        Assert.True(any.Matches("yahoo.com", "anyone@elsewhere.test"));
        Assert.True(any.Matches("yahoo.com", null));
        // Neither a subdomain nor a parent: each signs for itself.
        Assert.False(any.Matches("arf.mail.yahoo.com", null));
        Assert.False(FeedbackProvider.Parse("arf.mail.yahoo.com")!.Matches("yahoo.com", null));

        var one = FeedbackProvider.Parse("hotmail.com staff@hotmail.com")!;
        Assert.True(one.Matches("hotmail.com", "Staff@Hotmail.com"));
        Assert.False(one.Matches("hotmail.com", "someone@hotmail.com"));
        Assert.False(one.Matches("hotmail.com", null));
        Assert.False(one.Matches("outlook.com", "staff@hotmail.com"));
    }
}
