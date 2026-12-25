using Rystem.CommunicationServices.Domains.Mail.Auth;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class SpamScoreTests
{
    private static SpamSignals Clean => new(Domains.Mail.SpfVerdict.Pass, DkimPassed: true, DkimFailed: false,
        DmarcFailed: false, Listed: false, BadGreeting: false, NoReverseDns: false, RiskyAttachment: false,
        Blocked: false, Allowed: false);

    [Fact]
    public void Authenticated_mail_from_a_proper_server_is_not_junk() =>
        Assert.Equal(SpamDisposition.Inbox, SpamScore.Judge(Clean).Disposition);

    [Fact]
    public void Unauthenticated_mail_from_a_strange_server_is_junk() =>
        Assert.Equal(SpamDisposition.Junk, SpamScore.Judge(Clean with
            { Spf = Domains.Mail.SpfVerdict.Fail, DkimPassed = false, BadGreeting = true }).Disposition);

    [Fact]
    public void Programs_attached_go_to_junk() =>
        Assert.Equal(SpamDisposition.Junk, SpamScore.Judge(Clean with { RiskyAttachment = true }).Disposition);

    [Fact]
    public void Very_bad_mail_is_refused() =>
        Assert.Equal(SpamDisposition.Refuse, SpamScore.Judge(Clean with
        {
            Spf = Domains.Mail.SpfVerdict.Fail, DkimPassed = false, DkimFailed = true, DmarcFailed = true, Listed = true,
            BadGreeting = true, NoReverseDns = true
        }).Disposition);

    [Fact]
    public void Blocked_senders_are_refused_and_allowed_ones_only_when_authenticated()
    {
        Assert.Equal(SpamDisposition.Refuse, SpamScore.Judge(Clean with { Blocked = true }).Disposition);
        Assert.Equal(SpamDisposition.Inbox, SpamScore.Judge(Clean with { Allowed = true, RiskyAttachment = true }).Disposition);
        Assert.Equal(SpamDisposition.Junk, SpamScore.Judge(Clean with
            { Allowed = true, Spf = Domains.Mail.SpfVerdict.Fail, DkimPassed = false, BadGreeting = true }).Disposition);
    }

    [Theory]
    [InlineData("mail.example.org", false)]
    [InlineData("[203.0.113.7]", false)]
    [InlineData("localhost", true)]
    [InlineData("203.0.113.7", true)]
    [InlineData("MX.Test", true)]
    public void A_greeting_that_no_real_server_would_give_is_noticed(string greeting, bool bad) =>
        Assert.Equal(bad, SpamScore.BadGreeting(greeting, "mx.test"));
}
