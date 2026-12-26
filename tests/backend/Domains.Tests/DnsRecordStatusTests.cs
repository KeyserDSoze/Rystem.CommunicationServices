using Rystem.CommunicationServices.Domains.Mail.Dns;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class DnsRecordStatusTests
{
    private static DesiredDnsRecord Record(DnsPurpose purpose, string? value, string? include = null) =>
        new(purpose.ToString(), purpose, "name.acme.org", DnsRecordType.Txt, value, DnsRequirement.Required, SpfInclude: include);

    private static readonly DesiredDnsRecord Ownership = Record(DnsPurpose.Ownership, "rystem-verification=abc");
    private static readonly DesiredDnsRecord Dkim = Record(DnsPurpose.Dkim, "v=DKIM1; k=rsa; h=sha256; p=QUJD");
    private static readonly DesiredDnsRecord Spf = Record(DnsPurpose.Spf, "v=spf1 include:spf.relay.net ~all", "spf.relay.net");
    private static readonly DesiredDnsRecord Dmarc = Record(DnsPurpose.Dmarc, "v=DMARC1; p=none");

    private static DnsRecordCheck Check(DesiredDnsRecord record, params string[] values) =>
        DnsRecordStatus.Evaluate(record, new(true, values));

    private static void Expect(DnsRecordCheck check, DnsRecordState state, DnsRecordReason reason, params string[] observed)
    {
        Assert.Equal((state, reason), (check.State, check.Reason));
        Assert.Equal(observed, check.Observed);
    }

    [Fact]
    public void An_unavailable_answer_is_never_absence()
    {
        foreach (var record in new[] { Ownership, Dkim, Spf, Dmarc })
            Expect(DnsRecordStatus.Evaluate(record, new(false, [])), DnsRecordState.Unavailable, DnsRecordReason.DnsUnavailable);
    }

    [Fact]
    public void Ownership_accepts_the_value_among_others_and_shows_only_relevant_ones()
    {
        Expect(Check(Ownership, "other", "rystem-verification=abc"), DnsRecordState.Published, DnsRecordReason.None,
            "rystem-verification=abc");
        Expect(Check(Ownership, "v=spf1 -all"), DnsRecordState.Missing, DnsRecordReason.NotFound);
        Expect(Check(Ownership, "secret=1", "rystem-verification=old"), DnsRecordState.Different, DnsRecordReason.ValueMismatch,
            "rystem-verification=old");
        Expect(Check(Ownership, "\"rystem-verification=abc\""), DnsRecordState.Different, DnsRecordReason.QuotedValue,
            "\"rystem-verification=abc\"");
    }

    [Fact]
    public void Dkim_needs_exactly_one_record_with_the_exact_value()
    {
        var value = Dkim.Value!;
        Expect(Check(Dkim, value), DnsRecordState.Published, DnsRecordReason.None, value);
        Expect(Check(Dkim), DnsRecordState.Missing, DnsRecordReason.NotFound);
        Expect(Check(Dkim, value + "X"), DnsRecordState.Different, DnsRecordReason.ValueMismatch, value + "X");
        Expect(Check(Dkim, "\"" + value + "\""), DnsRecordState.Different, DnsRecordReason.QuotedValue, "\"" + value + "\"");
        Expect(Check(Dkim, value, "v=DKIM1; p=old"), DnsRecordState.Conflict, DnsRecordReason.MultipleRecords, value, "v=DKIM1; p=old");
    }

    [Fact]
    public void Spf_keeps_an_existing_record_and_proposes_one_merged_value()
    {
        Expect(Check(Spf, "v=spf1 a include:spf.relay.net -all", "x"), DnsRecordState.Published, DnsRecordReason.None,
            "v=spf1 a include:spf.relay.net -all");
        var missing = Check(Spf, "unrelated");
        Expect(missing, DnsRecordState.Missing, DnsRecordReason.NotFound);
        Assert.Null(missing.Suggested);
        var merge = Check(Spf, "v=spf1 include:_spf.google.com ~all");
        Expect(merge, DnsRecordState.Different, DnsRecordReason.SpfIncludeMissing, "v=spf1 include:_spf.google.com ~all");
        Assert.Equal("v=spf1 include:_spf.google.com include:spf.relay.net ~all", merge.Suggested);
        var two = Check(Spf, "v=spf1 mx ~all", "v=spf1 include:spf.relay.net ~all");
        Expect(two, DnsRecordState.Conflict, DnsRecordReason.MultipleRecords, "v=spf1 mx ~all", "v=spf1 include:spf.relay.net ~all");
        Assert.Equal("v=spf1 mx include:spf.relay.net ~all", two.Suggested);
        Assert.Equal(DnsRecordReason.SpfRedirect, Check(Spf, "v=spf1 redirect=a.net").Reason);
        Assert.Equal((DnsRecordState.Conflict, DnsRecordReason.SpfTooManyLookups), (Check(Spf,
            "v=spf1 a mx a:1.net a:2.net a:3.net a:4.net a:5.net a:6.net a:7.net a:8.net -all").State,
            Check(Spf, "v=spf1 a mx a:1.net a:2.net a:3.net a:4.net a:5.net a:6.net a:7.net a:8.net -all").Reason));
        Assert.Equal((DnsRecordState.Different, DnsRecordReason.SpfInvalid), (Check(Spf, "v=spf1 bogus").State, Check(Spf, "v=spf1 bogus").Reason));
        Assert.Equal((DnsRecordState.Different, DnsRecordReason.SpfAllowsAll), (Check(Spf, "v=spf1 +all").State, Check(Spf, "v=spf1 +all").Reason));
        Expect(Check(Spf, "\"v=spf1 include:spf.relay.net ~all\""), DnsRecordState.Different, DnsRecordReason.QuotedValue,
            "\"v=spf1 include:spf.relay.net ~all\"");
    }

    [Fact]
    public void Spf_without_an_include_is_not_configured_and_still_shows_the_current_record()
    {
        var check = Check(Record(DnsPurpose.Spf, null), "v=spf1 mx -all", "other");
        Expect(check, DnsRecordState.NotConfigured, DnsRecordReason.NotConfigured, "v=spf1 mx -all");
        Assert.Null(check.Suggested);
    }

    [Fact]
    public void An_existing_dmarc_policy_is_kept()
    {
        Expect(Check(Dmarc, "v=DMARC1; p=reject; rua=mailto:a@acme.org"), DnsRecordState.Published, DnsRecordReason.None,
            "v=DMARC1; p=reject; rua=mailto:a@acme.org");
        Expect(Check(Dmarc, "something"), DnsRecordState.Missing, DnsRecordReason.NotFound);
        Assert.Equal((DnsRecordState.Different, DnsRecordReason.DmarcInvalid), (Check(Dmarc, "v=DMARC1; p=all").State, Check(Dmarc, "v=DMARC1; p=all").Reason));
        Assert.Equal(DnsRecordReason.DmarcInvalid, Check(Dmarc, "v=DMARC1; rua=mailto:a@acme.org").Reason);
        Expect(Check(Dmarc, "v=DMARC1; p=none", "v=DMARC1; p=reject"), DnsRecordState.Conflict, DnsRecordReason.MultipleRecords,
            "v=DMARC1; p=none", "v=DMARC1; p=reject");
        Assert.Equal(DnsRecordReason.QuotedValue, Check(Dmarc, "\"v=DMARC1; p=none\"").Reason);
    }

    [Fact]
    public void An_alias_is_followed_for_spf_and_dmarc_only()
    {
        DnsRecordCheck Alias(DesiredDnsRecord record, params string[] values) =>
            DnsRecordStatus.Evaluate(record, new(true, values, "target.provider.net"));
        Expect(Alias(Dkim, Dkim.Value!), DnsRecordState.Conflict, DnsRecordReason.CnameConflict, "target.provider.net");
        Expect(Alias(Ownership, Ownership.Value!), DnsRecordState.Conflict, DnsRecordReason.CnameConflict, "target.provider.net");
        Assert.Equal(DnsRecordState.Published, Alias(Dmarc, "v=DMARC1; p=none").State);
        Assert.Equal(DnsRecordState.Published, Alias(Spf, "v=spf1 include:spf.relay.net -all").State);
        Expect(Alias(Dmarc), DnsRecordState.Conflict, DnsRecordReason.CnameConflict, "target.provider.net");
        var spf = Alias(Spf, "v=spf1 -all");
        Expect(spf, DnsRecordState.Conflict, DnsRecordReason.CnameConflict, "target.provider.net");
        Assert.Null(spf.Suggested);
    }

    [Fact]
    public void A_name_with_the_domain_appended_twice_is_recognized()
    {
        var check = DnsRecordStatus.Evaluate(Ownership, new(true, []), new(true, [Ownership.Value!]));
        Expect(check, DnsRecordState.Missing, DnsRecordReason.NameDoubled, Ownership.Value!);
        Assert.Equal(DnsRecordReason.NotFound,
            DnsRecordStatus.Evaluate(Ownership, new(true, []), new(true, ["unrelated"])).Reason);
    }

    [Fact]
    public void Observed_values_are_bounded()
    {
        var check = Check(Dkim, Enumerable.Range(0, 9).Select(i => new string((char)('a' + i), 2000)).ToArray());
        Assert.Equal(5, check.Observed.Count);
        Assert.All(check.Observed, x => Assert.Equal(1000, x.Length));
    }

    [Theory]
    [InlineData("0 1 993 IMAP.platform.net.", DnsRecordState.Published, DnsRecordReason.None)]
    [InlineData("10 5 993 imap.platform.net", DnsRecordState.Published, DnsRecordReason.None)]
    [InlineData("0 1 143 imap.platform.net", DnsRecordState.Different, DnsRecordReason.ValueMismatch)]
    [InlineData("0 1 993 imap.other.net", DnsRecordState.Different, DnsRecordReason.ValueMismatch)]
    public void A_service_record_is_published_when_port_and_host_match(string observed, DnsRecordState state, DnsRecordReason reason)
    {
        var record = new DesiredDnsRecord("srv_imaps", DnsPurpose.ClientDiscovery, "_imaps._tcp.acme.org", DnsRecordType.Srv,
            "0 1 993 imap.platform.net", DnsRequirement.Recommended);

        var check = DnsRecordStatus.Evaluate(record, new(true, [observed]));

        Assert.Equal((state, reason), (check.State, check.Reason));
        Assert.Equal(DnsRecordState.Missing, DnsRecordStatus.Evaluate(record, new(true, [])).State);
    }
}
