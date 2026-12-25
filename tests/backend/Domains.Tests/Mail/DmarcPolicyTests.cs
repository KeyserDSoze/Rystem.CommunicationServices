using Rystem.CommunicationServices.Domains.Mail.Auth;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class DmarcPolicyTests
{
    private static string Organization(string domain) => string.Join('.', domain.Split('.')[^2..]);

    [Fact]
    public void Records_are_parsed_strictly_enough()
    {
        var record = DmarcRecord.Parse("v=DMARC1; p=reject; sp=quarantine; adkim=s; aspf=r; pct=50; rua=mailto:a@b.test")!;
        Assert.Equal((DmarcPolicy.Reject, DmarcPolicy.Quarantine, true, false, 50),
            (record.Policy, record.SubdomainPolicy, record.StrictDkim, record.StrictSpf, record.Percentage));
        Assert.Equal(DmarcPolicy.None, DmarcRecord.Parse("v=DMARC1;p=none")!.SubdomainPolicy);
        Assert.Null(DmarcRecord.Parse("p=reject; v=DMARC1"));
        Assert.Null(DmarcRecord.Parse("v=DMARC1; p=destroy"));
        Assert.Null(DmarcRecord.Parse("v=DMARC1"));
        Assert.Null(DmarcRecord.Parse("v=DMARC10; p=none"));
    }

    [Theory]
    [InlineData("example.org", "example.org", false, true)]
    [InlineData("mail.example.org", "example.org", false, true)]
    [InlineData("mail.example.org", "example.org", true, false)]
    [InlineData("example.org", "example.net", false, false)]
    public void Alignment_uses_the_organizational_domain(string from, string authenticated, bool strict, bool expected) =>
        Assert.Equal(expected, DmarcEvaluation.Aligned(from, authenticated, strict, Organization));

    [Fact]
    public void An_aligned_pass_of_either_method_passes()
    {
        var record = DmarcRecord.Parse("v=DMARC1; p=reject")!;
        Assert.Equal(DmarcOutcome.Pass, DmarcEvaluation.Evaluate(record, "news.example.org", false, "example.org", [], Organization, 0).Outcome);
        Assert.Equal(DmarcOutcome.Pass, DmarcEvaluation.Evaluate(record, "example.org", false, null, ["sig.example.org"], Organization, 0).Outcome);
        var failed = DmarcEvaluation.Evaluate(record, "example.org", false, "bulk.test", ["bulk.test"], Organization, 0);
        Assert.Equal((DmarcOutcome.Fail, DmarcPolicy.Reject), (failed.Outcome, failed.Applied));
    }

    [Fact]
    public void Subdomain_policy_and_percentage_apply()
    {
        var record = DmarcRecord.Parse("v=DMARC1; p=reject; sp=none")!;
        Assert.Equal(DmarcPolicy.None, DmarcEvaluation.Evaluate(record, "news.example.org", true, null, [], Organization, 0).Applied);
        var sampled = DmarcRecord.Parse("v=DMARC1; p=reject; pct=20")!;
        Assert.Equal(DmarcPolicy.Reject, DmarcEvaluation.Evaluate(sampled, "example.org", false, null, [], Organization, 19).Applied);
        Assert.Equal(DmarcPolicy.Quarantine, DmarcEvaluation.Evaluate(sampled, "example.org", false, null, [], Organization, 20).Applied);
    }
}
