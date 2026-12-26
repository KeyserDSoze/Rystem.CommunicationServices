using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class DnsDesiredRecordsTests
{
    private const string Name = "mail.acme.org";
    private static readonly Guid First = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid Second = Guid.Parse("22222222-2222-4222-8222-222222222222");

    private static DomainRegistration Domain(bool verified = true, bool enabled = true, bool claimed = true, bool allowed = true) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Name, "rystem-verification=abc", verified, null, enabled, claimed, allowed);

    private static DkimDnsKey Key(Guid id, string state) =>
        new(id, "s" + id.ToString("N") + "._domainkey." + Name, "v=DKIM1; k=rsa; h=sha256; p=" + state, state);

    private static IReadOnlyList<DesiredDnsRecord> Compose(DomainRegistration domain, string? include = "spf.relay.net",
        params DkimDnsKey[] keys) =>
        DesiredDnsRecords.Compose(domain, keys, SenderDnsRequirements.ForRelay(domain.Name, include), DomainMailCapabilities.None);

    [Fact]
    public void A_verified_domain_lists_every_record_with_its_purpose_and_requirement()
    {
        var records = Compose(Domain(), keys: [Key(First, "active")]);
        Assert.Equal(
            [
                ("ownership", DnsPurpose.Ownership, "_rystem-verification.mail.acme.org", "rystem-verification=abc", DnsRequirement.Required),
                ("dkim:" + First, DnsPurpose.Dkim, "s11111111111141118111111111111111._domainkey.mail.acme.org",
                    "v=DKIM1; k=rsa; h=sha256; p=active", DnsRequirement.Required),
                ("spf", DnsPurpose.Spf, "mail.acme.org", "v=spf1 include:spf.relay.net ~all", DnsRequirement.Recommended),
                ("dmarc", DnsPurpose.Dmarc, "_dmarc.mail.acme.org", "v=DMARC1; p=none", DnsRequirement.Recommended)
            ],
            records.Select(x => (x.Id, x.Purpose, x.Name, x.Value!, x.Requirement)));
        Assert.All(records, x => Assert.Equal((DnsRecordType.Txt, 3600), (x.Type, x.Ttl)));
        Assert.Equal(new DkimRecordKey(First, "active"), records[1].Key);
        Assert.Equal("spf.relay.net", records[2].SpfInclude);
    }

    [Theory]
    [InlineData(false, true, true, true)]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, false)]
    public void Only_the_ownership_record_is_asked_before_the_domain_is_usable(bool verified, bool enabled, bool claimed, bool allowed)
    {
        var records = Compose(Domain(verified, enabled, claimed, allowed), keys: [Key(First, "pending")]);
        Assert.Equal("ownership", Assert.Single(records).Id);
    }

    [Fact]
    public void Dkim_keys_are_listed_by_state_and_revoked_keys_are_left_out()
    {
        var retiring = Key(First, "retiring");
        var records = Compose(Domain(), keys: [retiring, Key(Second, "pending"), Key(Guid.NewGuid(), "revoked")]);
        Assert.Equal([("retiring", DnsRequirement.Recommended), ("pending", DnsRequirement.Required)],
            records.Where(x => x.Purpose == DnsPurpose.Dkim).Select(x => (x.Key!.State, x.Requirement)));
    }

    [Fact]
    public void Spf_without_a_known_include_has_no_value()
    {
        var spf = Compose(Domain(), include: null).Single(x => x.Purpose == DnsPurpose.Spf);
        Assert.Null(spf.Value);
        Assert.Null(spf.SpfInclude);
    }

    [Theory]
    [InlineData(TransportKind.PlatformRelay, "platform.net")]
    [InlineData(TransportKind.TenantRelay, "tenant.net")]
    [InlineData(TransportKind.Direct, null)]
    [InlineData(null, null)]
    public void The_selected_relay_decides_the_include(TransportKind? selected, string? expected) =>
        Assert.Equal(expected, SenderDnsRequirements.RelayInclude(selected, "platform.net", "tenant.net"));

    [Fact]
    public void A_relay_sending_with_the_from_address_needs_spf_and_dmarc_on_the_domain() =>
        Assert.Equal(
            [
                new SenderDnsRequirement(SenderDnsRequirementKind.Spf, Name, false, "spf.relay.net"),
                new SenderDnsRequirement(SenderDnsRequirementKind.Dmarc, "_dmarc." + Name, false)
            ],
            SenderDnsRequirements.ForRelay(Name, "spf.relay.net"));

    [Theory]
    [InlineData("acme.org", "acme.org", "@")]
    [InlineData("_dmarc.acme.org", "acme.org", "_dmarc")]
    [InlineData("_rystem-verification.mail.acme.org", "acme.org", "_rystem-verification.mail")]
    [InlineData("other.net", "acme.org", "other.net")]
    public void Names_are_also_given_relative_to_the_zone(string name, string zone, string expected) =>
        Assert.Equal(expected, DesiredDnsRecords.RelativeName(name, zone));

    [Fact]
    public void A_receiving_domain_asks_for_one_mail_exchanger_that_may_not_share_the_name()
    {
        var records = DesiredDnsRecords.Compose(Domain(), [], SenderDnsRequirements.ForRelay(Name, "spf.relay.net"),
            new DomainMailCapabilities(Inbound: true, InboundHost: "mx.platform.test"));
        var inbound = Assert.Single(records, x => x.Purpose == DnsPurpose.Inbound);
        Assert.Equal(("inbound_mx", Name, DnsRecordType.Mx, "10 mx.platform.test", DnsRequirement.Required),
            (inbound.Id, inbound.Name, inbound.Type, inbound.Value, inbound.Requirement));
        DnsRecordCheck Check(params string[] values) =>
            DnsRecordStatus.Evaluate(inbound, new DnsObservation(true, values));
        Assert.Equal(DnsRecordState.Published, Check("5 MX.platform.test.").State);
        Assert.Equal(DnsRecordState.Conflict, Check("10 mx.platform.test", "20 old.example.org").State);
        Assert.Equal(DnsRecordState.Different, Check("10 old.example.org").State);
        Assert.Equal(DnsRecordState.Missing, Check().State);
        // Replacing someone else's mail server needs a person's approval.
        var change = Assert.Single(DnsPlanner.Plan([inbound], [new(Name, DnsRecordType.Mx, ["10 old.example.org"])], []));
        Assert.Equal((DnsChangeKind.Replace, true), (change.Kind, change.RequiresApproval));
    }

    [Fact]
    public void A_domain_with_mail_programs_lists_the_service_records_of_rfc_6186_and_8314()
    {
        var records = DesiredDnsRecords.Compose(Domain(), [], [], new(Imap: true, Submission: true, Autodiscovery: true,
            ImapHost: "imap.platform.net", SubmissionHost: "smtp.platform.net", AutodiscoverHost: "mail.platform.net"));

        Assert.Equal(
            [
                ("srv_imaps", "_imaps._tcp.mail.acme.org", "0 1 993 imap.platform.net"),
                ("srv_submissions", "_submissions._tcp.mail.acme.org", "0 1 465 smtp.platform.net"),
                ("srv_submission", "_submission._tcp.mail.acme.org", "0 1 587 smtp.platform.net"),
                ("srv_autodiscover", "_autodiscover._tcp.mail.acme.org", "0 0 443 mail.platform.net")
            ],
            records.Skip(1).Select(x => (x.Id, x.Name, x.Value!)));
        Assert.All(records.Skip(1), x => Assert.Equal((DnsRecordType.Srv, DnsPurpose.ClientDiscovery, DnsRequirement.Recommended),
            (x.Type, x.Purpose, x.Requirement)));
    }

    [Fact]
    public void Nothing_is_asked_for_a_server_that_is_not_configured()
    {
        var records = DesiredDnsRecords.Compose(Domain(), [], [], new(Imap: true, Submission: true, Autodiscovery: true,
            SubmissionHost: "smtp.platform.net"));

        Assert.Equal(["ownership", "srv_submissions", "srv_submission"], records.Select(x => x.Id));
    }
}
