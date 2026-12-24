using Rystem.CommunicationServices.Domains.Mail.Dns;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class SpfRecordTests
{
    private const string Include = "spf.relay.net";

    [Theory]
    [InlineData("v=spf1", true)]
    [InlineData("V=SPF1 -all", true)]
    [InlineData("v=spf10 -all", false)]
    [InlineData("google-site-verification=abc", false)]
    public void Spf_records_are_recognized(string value, bool expected) => Assert.Equal(expected, SpfRecord.IsSpf(value));

    [Theory]
    [InlineData("spf.relay.net", "spf.relay.net")]
    [InlineData("  include:SPF.Protection.Outlook.com. ", "spf.protection.outlook.com")]
    [InlineData("_spf.google.com", "_spf.google.com")]
    [InlineData("relay", null)]
    [InlineData("v=spf1 include:x.net ~all", null)]
    [InlineData("two.net three.net", null)]
    [InlineData("192.0.2.1", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void An_include_is_one_host_name(string? value, string? expected) =>
        Assert.Equal(expected, SpfRecord.IncludeHost(value));

    [Fact]
    public void Without_a_record_the_default_is_proposed()
    {
        Assert.Equal("v=spf1 include:spf.relay.net ~all", SpfRecord.Default(Include));
        Assert.Equal(new(SpfState.Missing, "v=spf1 include:spf.relay.net ~all"), SpfRecord.Assess(["other text"], Include));
    }

    [Theory]
    [InlineData("v=spf1 include:spf.relay.net ~all")]
    [InlineData("v=spf1 ip4:192.0.2.0/24 +include:SPF.Relay.Net. -all")]
    [InlineData("v=spf1 include:spf.relay.net redirect=other.net")]
    [InlineData("v=spf1 include:spf.relay.net")]
    public void A_record_that_already_includes_the_host_is_kept(string record) =>
        Assert.Equal(new(SpfState.Satisfied), SpfRecord.Assess([record], Include));

    [Theory]
    [InlineData("v=spf1 include:_spf.google.com ~all", "v=spf1 include:_spf.google.com include:spf.relay.net ~all")]
    [InlineData("v=spf1  mx a:web.acme.org/24  -all", "v=spf1 mx a:web.acme.org/24 include:spf.relay.net -all")]
    [InlineData("v=spf1 ip4:192.0.2.1 ?all exp=why.acme.org", "v=spf1 ip4:192.0.2.1 include:spf.relay.net ?all exp=why.acme.org")]
    [InlineData("v=spf1 ip6:2001:db8::/32", "v=spf1 ip6:2001:db8::/32 include:spf.relay.net")]
    [InlineData("v=spf1", "v=spf1 include:spf.relay.net")]
    [InlineData("v=spf1 -all include:spf.relay.net", "v=spf1 include:spf.relay.net -all")]
    [InlineData("v=spf1 -include:spf.relay.net mx ~all", "v=spf1 mx include:spf.relay.net ~all")]
    public void The_include_is_merged_before_all_and_everything_else_is_kept(string record, string merged) =>
        Assert.Equal(new(SpfState.Mergeable, merged), SpfRecord.Assess([record], Include));

    [Theory]
    [InlineData("v=spf1 +all", "v=spf1 include:spf.relay.net ~all")]
    [InlineData("v=spf1 include:spf.relay.net all", "v=spf1 include:spf.relay.net ~all")]
    public void A_record_that_allows_every_server_is_reported(string record, string proposal) =>
        Assert.Equal(new(SpfState.AllowsAll, proposal), SpfRecord.Assess([record], Include));

    [Theory]
    [InlineData("v=spf1 include:a.net ~all", "v=spf1 include:b.net mx ~all", "v=spf1 include:a.net include:b.net mx include:spf.relay.net ~all")]
    [InlineData("v=spf1 mx -all", "v=spf1 mx include:spf.relay.net -all", "v=spf1 mx include:spf.relay.net -all")]
    [InlineData("v=spf1 a -all", "v=spf1 mx ~all", "v=spf1 a mx include:spf.relay.net ~all")]
    public void Several_records_are_proposed_as_one(string first, string second, string proposal) =>
        Assert.Equal(new(SpfState.Multiple, proposal), SpfRecord.Assess([first, "unrelated", second], Include));

    [Fact]
    public void Several_records_that_cannot_be_combined_safely_get_no_proposal()
    {
        Assert.Equal(new(SpfState.Multiple), SpfRecord.Assess(["v=spf1 redirect=a.net", "v=spf1 mx -all"], Include));
        Assert.Equal(new(SpfState.Multiple), SpfRecord.Assess(["v=spf1 bogus", "v=spf1 mx -all"], Include));
    }

    [Theory]
    [InlineData("v=spf1 redirect=_spf.acme.org", SpfState.Redirect)]
    [InlineData("v=spf1 ip4:999.0.0.1 -all", SpfState.Invalid)]
    [InlineData("v=spf1 ip4:192.0.2.0/33 -all", SpfState.Invalid)]
    [InlineData("v=spf1 ipv4:192.0.2.1 -all", SpfState.Invalid)]
    [InlineData("v=spf1 include -all", SpfState.Invalid)]
    [InlineData("v=spf1 include:caffè.net -all", SpfState.Invalid)]
    [InlineData("v=spf1 a mx ptr include:a.net include:b.net include:c.net include:d.net include:e.net include:f.net exists:g.net -all", SpfState.TooManyLookups)]
    [InlineData("v=spf1 a mx ptr a:x.net include:a.net include:b.net include:c.net include:d.net include:e.net include:f.net exists:g.net -all", SpfState.TooManyLookups)]
    public void Records_that_need_a_person_get_no_proposal(string record, SpfState state) =>
        Assert.Equal(new(state), SpfRecord.Assess([record], Include));
}
