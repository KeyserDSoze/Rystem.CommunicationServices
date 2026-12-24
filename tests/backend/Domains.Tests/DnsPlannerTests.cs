using Rystem.CommunicationServices.Domains.Mail.Dns;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class DnsPlannerTests
{
    private static readonly DesiredDnsRecord Ownership =
        new("ownership", DnsPurpose.Ownership, "_rystem-verification.acme.org", DnsRecordType.Txt, "rystem-verification=abc", DnsRequirement.Required);
    private static readonly DesiredDnsRecord Dkim =
        new("dkim", DnsPurpose.Dkim, "s1._domainkey.acme.org", DnsRecordType.Txt, "v=DKIM1; p=ours", DnsRequirement.Required);
    private static readonly DesiredDnsRecord Spf = new("spf", DnsPurpose.Spf, "acme.org", DnsRecordType.Txt,
        "v=spf1 include:spf.relay.net ~all", DnsRequirement.Recommended, SpfInclude: "spf.relay.net");
    private static readonly DesiredDnsRecord Dmarc =
        new("dmarc", DnsPurpose.Dmarc, "_dmarc.acme.org", DnsRecordType.Txt, "v=DMARC1; p=none", DnsRequirement.Recommended);
    private static readonly DesiredDnsRecord Mx = new("mx", DnsPurpose.Spf, "acme.org", DnsRecordType.Mx,
        "10 mx.platform.net", DnsRequirement.Required);

    private static DnsZoneRecordSet Txt(string name, params string[] values) => new(name, DnsRecordType.Txt, values);

    private static DnsPlanChange One(DesiredDnsRecord record, params DnsZoneRecordSet[] zone) =>
        Assert.Single(DnsPlanner.Plan([record], zone, []));

    private static void Expect(DnsPlanChange change, DnsChangeKind kind, bool approval = false, string[]? add = null, string[]? remove = null)
    {
        Assert.Equal((kind, approval), (change.Kind, change.RequiresApproval));
        Assert.Equal(add ?? [], change.Add);
        Assert.Equal(remove ?? [], change.Remove);
    }

    [Fact]
    public void An_empty_zone_gets_exactly_the_desired_values()
    {
        var plan = DnsPlanner.Plan([Ownership, Dkim, Spf, Dmarc], [], []);
        Assert.Equal(4, plan.Count);
        foreach (var (change, record) in plan.Zip([Ownership, Dkim, Spf, Dmarc]))
        {
            Assert.Equal((record.Name, DnsRecordType.Txt), (change.Name, change.Type));
            Expect(change, DnsChangeKind.Create, add: [record.Value!]);
        }
    }

    [Fact]
    public void Present_values_are_satisfied_and_unrelated_values_are_preserved()
    {
        Expect(One(Ownership, Txt(Ownership.Name, "other", Ownership.Value!)), DnsChangeKind.Satisfied);
        Expect(One(Ownership, Txt(Ownership.Name, "other")), DnsChangeKind.AddValue, add: [Ownership.Value!]);
        Expect(One(Spf, Txt("acme.org", "google-site-verification=1")), DnsChangeKind.AddValue, add: [Spf.Value!]);
        Expect(One(Spf, Txt("acme.org", "v=spf1 mx include:spf.relay.net -all")), DnsChangeKind.Satisfied);
    }

    [Fact]
    public void An_spf_record_is_replaced_only_with_approval_by_a_merged_one()
    {
        var change = One(Spf, Txt("acme.org", "v=spf1 mx -all", "keep me"));
        Expect(change, DnsChangeKind.Replace, true, ["v=spf1 mx include:spf.relay.net -all"], ["v=spf1 mx -all"]);
        Assert.Equal(DnsRecordReason.SpfIncludeMissing, change.Reason);
    }

    [Theory]
    [InlineData("v=spf1 redirect=a.net")]
    [InlineData("v=spf1 bogus")]
    [InlineData("v=spf1 a mx a:1.net a:2.net a:3.net a:4.net a:5.net a:6.net a:7.net a:8.net -all")]
    public void Spf_that_needs_a_person_is_left_to_them(string record) =>
        Expect(One(Spf, Txt("acme.org", record)), DnsChangeKind.Manual);

    [Fact]
    public void Several_spf_records_are_left_to_a_person() =>
        Expect(One(Spf, Txt("acme.org", "v=spf1 a -all", "v=spf1 mx -all")), DnsChangeKind.Manual);

    [Fact]
    public void An_existing_dmarc_record_is_never_written()
    {
        Expect(One(Dmarc, Txt(Dmarc.Name, "v=DMARC1; p=reject")), DnsChangeKind.Satisfied);
        Expect(One(Dmarc, Txt(Dmarc.Name, "v=DMARC1; p=bogus")), DnsChangeKind.Manual);
        Expect(One(Dmarc, Txt(Dmarc.Name, "v=DMARC1; p=none", "v=DMARC1; p=reject")), DnsChangeKind.Manual);
    }

    [Fact]
    public void A_different_value_on_our_selector_or_an_alias_blocks()
    {
        Expect(One(Dkim, Txt(Dkim.Name, "v=DKIM1; p=theirs")), DnsChangeKind.Blocked);
        Expect(One(Dkim, new DnsZoneRecordSet(Dkim.Name, DnsRecordType.Cname, ["x.provider.net"])), DnsChangeKind.Blocked);
        Expect(One(Spf, new DnsZoneRecordSet("acme.org", DnsRecordType.Txt, ["a"], Unmanaged: true)), DnsChangeKind.Blocked);
    }

    [Fact]
    public void Mx_elsewhere_is_replaced_as_a_whole_with_approval()
    {
        Expect(One(Mx), DnsChangeKind.Create, add: ["10 mx.platform.net"]);
        Expect(One(Mx, new DnsZoneRecordSet("acme.org", DnsRecordType.Mx, ["10 mx.platform.net"])), DnsChangeKind.Satisfied);
        foreach (var existing in new[] { new[] { "10 mx.other.net", "20 mx2.other.net" }, ["0 ."] })
            Expect(One(Mx, new DnsZoneRecordSet("acme.org", DnsRecordType.Mx, existing)), DnsChangeKind.Replace, true,
                ["10 mx.platform.net"], existing);
    }

    [Fact]
    public void Only_owned_values_no_longer_desired_are_removed()
    {
        var zone = new[]
        {
            Txt("s0._domainkey.acme.org", "v=DKIM1; p=revoked", "added by someone"),
            new DnsZoneRecordSet("old.acme.org", DnsRecordType.Mx, ["10 mx.platform.net"]),
            Txt(Dkim.Name, Dkim.Value!)
        };
        var plan = DnsPlanner.Plan([Dkim], zone,
        [
            new("s0._domainkey.acme.org", DnsRecordType.Txt, "v=DKIM1; p=revoked"),
            new("old.acme.org", DnsRecordType.Mx, "10 mx.platform.net"),
            new(Dkim.Name, DnsRecordType.Txt, Dkim.Value!),
            new("gone.acme.org", DnsRecordType.Txt, "already removed")
        ]);
        Assert.Equal(3, plan.Count);
        Expect(plan[0], DnsChangeKind.Satisfied);
        Expect(plan[1], DnsChangeKind.Remove, remove: ["v=DKIM1; p=revoked"]);
        Expect(plan[2], DnsChangeKind.Remove, true, remove: ["10 mx.platform.net"]);
    }

    [Fact]
    public void A_record_without_a_value_is_left_to_a_person()
    {
        var change = One(Spf with { Value = null, SpfInclude = null });
        Expect(change, DnsChangeKind.Manual);
        Assert.Equal(DnsRecordReason.NotConfigured, change.Reason);
    }
}
