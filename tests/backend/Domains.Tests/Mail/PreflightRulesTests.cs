using System.Net;
using Rystem.CommunicationServices.Domains.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class PreflightRulesTests
{
    private static PreflightResult[] All(PreflightOutcome outcome = PreflightOutcome.Passed) =>
        Enum.GetValues<PreflightCheck>().Select(check => new PreflightResult(check, outcome, "ok")).ToArray();

    [Fact]
    public void An_address_passes_only_when_every_one_of_the_seven_checks_passed()
    {
        Assert.Equal(7, All().Length);
        Assert.True(PreflightRules.Passed(All()));
        Assert.False(PreflightRules.Passed(All().Skip(1).ToArray()));
        Assert.False(PreflightRules.Passed(All().Append(new(PreflightCheck.Spf, PreflightOutcome.Failed, "spf_not_authorized")).ToArray()));
        var inconclusive = All();
        inconclusive[3] = inconclusive[3] with { Outcome = PreflightOutcome.Inconclusive };
        Assert.False(PreflightRules.Passed(inconclusive));
    }

    [Theory]
    [InlineData("198.51.100.7", "7.100.51.198.zen.example.test")]
    [InlineData("2001:db8::1", "1.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.8.b.d.0.1.0.0.2.zen.example.test")]
    public void Blocklists_are_asked_about_the_reversed_address(string address, string expected) =>
        Assert.Equal(expected, PreflightRules.BlocklistName(IPAddress.Parse(address), "zen.example.test"));

    [Theory]
    [InlineData(BlocklistLookup.NotFound, "", PreflightOutcome.Passed, "not_listed")]
    [InlineData(BlocklistLookup.Found, "127.0.0.2", PreflightOutcome.Failed, "listed")]
    [InlineData(BlocklistLookup.Found, "127.0.0.2;127.255.255.254", PreflightOutcome.Failed, "listed")]
    // Spamhaus answers 127.255.255.x when it refuses the query: that is no answer about the address.
    [InlineData(BlocklistLookup.Found, "127.255.255.254", PreflightOutcome.Inconclusive, "blocklist_refused")]
    [InlineData(BlocklistLookup.Found, "203.0.113.9", PreflightOutcome.Inconclusive, "blocklist_refused")]
    [InlineData(BlocklistLookup.Unavailable, "", PreflightOutcome.Inconclusive, "blocklist_unavailable")]
    public void Only_an_absent_name_means_not_listed(BlocklistLookup lookup, string answers, PreflightOutcome outcome, string code) =>
        Assert.Equal((outcome, code), PreflightRules.Blocklist(lookup, answers.Split(';', StringSplitOptions.RemoveEmptyEntries)));
}
