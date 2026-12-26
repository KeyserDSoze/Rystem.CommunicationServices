using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Dns;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class BoundedDnsZoneProviderTests
{
    private readonly InMemoryDnsZoneProvider zone = new("example.test", ["ns1.provider.test"]);
    private IDnsZoneProvider Bounded(params DnsRecordType[] writable) => new BoundedDnsZoneProvider(zone,
        ["a.b.example.test", "mail.example.test"], writable.Length > 0 ? writable : [DnsRecordType.Txt, DnsRecordType.Mx]);

    private async Task<DnsProviderStatus> Write(IDnsZoneProvider provider, string name, DnsRecordType type) =>
        Assert.Single((await provider.ApplyAsync([new(new(name, type), 3600, ["value"], [], null)], default)).Changes).Status;

    [Theory]
    [InlineData("mail.example.test", DnsRecordType.Txt)]
    [InlineData("_dmarc.mail.example.test", DnsRecordType.Txt)]
    [InlineData("s1._domainkey.a.b.example.test", DnsRecordType.Txt)]
    [InlineData("bounce.mail.example.test", DnsRecordType.Mx)]
    public async Task Names_at_or_below_a_domain_of_the_organization_are_written(string name, DnsRecordType type)
    {
        Assert.Equal(DnsProviderStatus.Success, await Write(Bounded(), name, type));
        Assert.Single(zone.Writes);
    }

    [Theory]
    // The zone itself, a sibling, a name that only ends alike, a parent and another zone (005-AC-15).
    [InlineData("example.test")]
    [InlineData("other.example.test")]
    [InlineData("evilmail.example.test")]
    [InlineData("b.example.test")]
    [InlineData("mail.example.test.attacker.test")]
    [InlineData("mail.another.test")]
    [InlineData("Mail.example.test")]
    [InlineData("mail.example.test.")]
    [InlineData("x..mail.example.test")]
    [InlineData("../mail.example.test")]
    [InlineData("*.mail.example.test")]
    public async Task Other_names_are_refused_before_the_provider_is_called(string name)
    {
        Assert.Equal(DnsProviderStatus.Unauthorized, await Write(Bounded(), name, DnsRecordType.Txt));
        var read = await Bounded().ReadAsync([new(name, DnsRecordType.Txt)], default);
        Assert.Equal((DnsProviderStatus.Unauthorized, 0), (read.Status, read.Sets.Count));
        Assert.Empty(zone.Writes);
        Assert.Empty(zone.Reads);
    }

    [Theory]
    [InlineData(DnsRecordType.Cname)]
    [InlineData(DnsRecordType.Ns)]
    [InlineData(DnsRecordType.A)]
    [InlineData(DnsRecordType.Mx)]
    public async Task Only_consented_types_are_written(DnsRecordType type)
    {
        Assert.Equal(DnsProviderStatus.Unauthorized, await Write(Bounded(DnsRecordType.Txt), "mail.example.test", type));
        Assert.Empty(zone.Writes);
    }

    [Fact]
    public async Task Address_records_are_never_read_and_delegations_only_above_a_domain()
    {
        var bounded = Bounded();
        Assert.Equal(DnsProviderStatus.Success, (await bounded.ReadAsync([new("mail.example.test", DnsRecordType.Cname),
            new("b.example.test", DnsRecordType.Ns), new("a.b.example.test", DnsRecordType.Ns)], default)).Status);
        foreach (var key in new DnsRecordKey[] { new("mail.example.test", DnsRecordType.A), new("b.example.test", DnsRecordType.Txt),
            new("example.test", DnsRecordType.Ns), new("c.example.test", DnsRecordType.Ns) })
            Assert.Equal(DnsProviderStatus.Unauthorized, (await bounded.ReadAsync([key], default)).Status);
        Assert.Equal(3, zone.Reads.Count);
    }

    [Fact]
    public async Task Service_records_are_read_and_written_only_when_consented()
    {
        var key = new DnsRecordKey("_submissions._tcp.mail.example.test", DnsRecordType.Srv);
        Assert.Equal(DnsProviderStatus.Unauthorized, await Write(Bounded(), key.Name, key.Type));
        Assert.Equal(DnsProviderStatus.Success, await Write(Bounded(DnsRecordType.Srv), key.Name, key.Type));
        Assert.Equal(DnsProviderStatus.Success, (await Bounded().ReadAsync([key], default)).Status);
    }

    [Fact]
    public async Task A_refused_change_keeps_its_place_and_the_others_are_applied()
    {
        var result = await Bounded().ApplyAsync([
            new(new("example.test", DnsRecordType.Txt), 3600, ["x"], [], null),
            new(new("mail.example.test", DnsRecordType.Txt), 3600, ["y"], [], null),
            new(new("mail.example.test", DnsRecordType.Txt), 3600, ["z"], [],
                new(new("example.test", DnsRecordType.Txt), 300, ["apex"]))], default);
        Assert.Equal([DnsProviderStatus.Unauthorized, DnsProviderStatus.Success, DnsProviderStatus.Unauthorized],
            result.Changes.Select(x => x.Status));
        Assert.Equal(["y"], Assert.Single(zone.Writes).Add);
    }

    [Fact]
    public async Task A_domain_outside_the_zone_grants_nothing()
    {
        var bounded = new BoundedDnsZoneProvider(zone, ["another.test"], [DnsRecordType.Txt]);
        Assert.Equal(DnsProviderStatus.Unauthorized, await Write(bounded, "another.test", DnsRecordType.Txt));
        Assert.Empty(zone.Writes);
    }
}
