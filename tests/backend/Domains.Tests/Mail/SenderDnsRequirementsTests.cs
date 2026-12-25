using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class SenderDnsRequirementsTests
{
    private static IReadOnlyList<DesiredDnsRecord> Records(string? bounce = "mx.platform.test", string? include = "spf.platform.test")
    {
        var domain = new DomainRegistration(Guid.NewGuid(), Guid.NewGuid(), "example.test", "rystem-verification=x",
            true, null, true, true);
        return DesiredDnsRecords.Compose(domain, [], SenderDnsRequirements.ForDirect(domain.Name, "bounce", bounce, include),
            DomainMailCapabilities.None);
    }

    private static DesiredDnsRecord Single(string id) => Records().Single(x => x.Id == id);

    [Fact]
    public void Direct_delivery_requires_the_return_path_records_and_dmarc()
    {
        var mx = Single("return_mx");
        Assert.Equal((DnsPurpose.ReturnPath, "bounce.example.test", DnsRecordType.Mx, "10 mx.platform.test", DnsRequirement.Required),
            (mx.Purpose, mx.Name, mx.Type, mx.Value, mx.Requirement));
        var spf = Single("spf");
        Assert.Equal(("bounce.example.test", "v=spf1 include:spf.platform.test ~all", DnsRequirement.Required),
            (spf.Name, spf.Value, spf.Requirement));
        var dmarc = Single("dmarc");
        Assert.Equal(("_dmarc.example.test", DnsRequirement.Required), (dmarc.Name, dmarc.Requirement));
    }

    [Fact]
    public void Missing_platform_settings_leave_the_values_unknown()
    {
        var records = Records(null, null);
        Assert.Null(records.Single(x => x.Id == "return_mx").Value);
        Assert.Null(records.Single(x => x.Id == "spf").Value);
    }

    [Theory]
    [InlineData("10 mx.platform.test", DnsRecordState.Published, DnsRecordReason.None)]
    [InlineData("5 MX.Platform.Test", DnsRecordState.Published, DnsRecordReason.None)]
    [InlineData("10 other.test", DnsRecordState.Different, DnsRecordReason.ValueMismatch)]
    [InlineData("10 mx.platform.test;20 other.test", DnsRecordState.Conflict, DnsRecordReason.MultipleRecords)]
    [InlineData("", DnsRecordState.Missing, DnsRecordReason.NotFound)]
    public void Only_the_platform_may_receive_the_returns(string observed, DnsRecordState state, DnsRecordReason reason)
    {
        var values = observed.Split(';', StringSplitOptions.RemoveEmptyEntries);
        var check = DnsRecordStatus.Evaluate(Single("return_mx"), new(true, values));
        Assert.Equal((state, reason), (check.State, check.Reason));
    }

    [Fact]
    public void Direct_readiness_is_every_required_record_published()
    {
        DnsRecordCheck Check(string id, params string[] values) => DnsRecordStatus.Evaluate(Single(id), new(true, values));
        Assert.Equal(DnsRecordState.Published, Check("spf", "v=spf1 include:spf.platform.test -all").State);
        Assert.Equal(DnsRecordState.Published, Check("dmarc", "v=DMARC1; p=none").State);
        Assert.Equal(DnsRecordState.Different, Check("spf", "v=spf1 ip4:192.0.2.1 -all").State);
    }

    [Fact]
    public void An_aligned_relay_needs_the_return_path_to_receive_bounces_and_recommends_spf_there()
    {
        var records = SenderDnsRequirements.ForAlignedRelay("example.test", "bounce", "mx.platform.test", null)
            .Select(DesiredDnsRecords.ForSending).ToArray();

        Assert.Equal([("return_mx", "bounce.example.test", DnsRequirement.Required),
                ("spf", "bounce.example.test", DnsRequirement.Recommended), ("dmarc", "_dmarc.example.test", DnsRequirement.Recommended)],
            records.Select(x => (x.Id, x.Name, x.Requirement)));
        Assert.Equal("10 mx.platform.test", records[0].Value);
        // The relay provider's include is not known.
        Assert.Null(records[1].Value);
    }
}
