using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>What can go wrong at a provider.</summary>
public enum ZoneFault
{
    Unauthorized, Forbidden, ZoneNotFound, RateLimited, ServerError,
    /// <summary>The write is carried out and its answer never arrives.</summary>
    LostAnswerAfterWrite,
    /// <summary>Somebody else changes the set between the adapter's read and its write.</summary>
    ChangedBeforeWrite
}

/// <summary>A zone behind a provider: what is in it, and how it can be made to misbehave.</summary>
public interface IZoneHarness : IDisposable
{
    IDnsZoneProvider Provider { get; }
    void Seed(DnsRecordKey key, int ttl, params string[] values);
    void SeedUnmanaged(DnsRecordKey key);
    IReadOnlyList<string>? Values(DnsRecordKey key);
    void Fail(ZoneFault fault);
}

/// <summary>The behaviour every DNS provider adapter must have (005-SC-003).</summary>
public abstract class DnsZoneProviderContractTests
{
    protected const string Zone = "example.test";
    private static readonly string[] Servers = ["ns1.provider.test", "ns2.provider.test"];
    protected abstract IZoneHarness Create(string zone, IReadOnlyList<string> nameServers);
    /// <summary>False where the provider cannot make adding a value conditional on the set being unchanged.</summary>
    protected virtual bool DetectsConcurrentAdditions => true;
    private IZoneHarness Create() => Create(Zone, Servers);

    private static readonly DnsRecordKey Txt = new("_dmarc." + Zone, DnsRecordType.Txt);
    private static readonly DnsRecordKey Apex = new(Zone, DnsRecordType.Txt);
    private static readonly CancellationToken None = CancellationToken.None;

    private static async Task<DnsRecordSet?> Read(IZoneHarness zone, DnsRecordKey key)
    {
        var result = await zone.Provider.ReadAsync([key], None);
        Assert.Equal(DnsProviderStatus.Success, result.Status);
        return result.Sets.SingleOrDefault(x => x.Key == key);
    }

    private static async Task<DnsProviderStatus> Apply(IZoneHarness zone, DnsSetChange change) =>
        Assert.Single((await zone.Provider.ApplyAsync([change], None)).Changes).Status;

    private static DnsSetChange Add(DnsRecordKey key, DnsRecordSet? expected, params string[] values) =>
        new(key, 3600, values, [], expected);

    [Fact]
    public async Task Access_check_reports_the_zone_name_servers()
    {
        using var zone = Create();
        var info = await zone.Provider.CheckAccessAsync(None);
        Assert.Equal(Zone, zone.Provider.ZoneName);
        Assert.Equal(DnsProviderStatus.Success, info.Status);
        Assert.Equal(Servers, info.NameServers.Order());
    }

    [Fact]
    public async Task Only_existing_requested_sets_are_read()
    {
        using var zone = Create();
        zone.Seed(Apex, 300, "other=1");
        var result = await zone.Provider.ReadAsync([Txt, Apex, new("missing." + Zone, DnsRecordType.Mx)], None);
        Assert.Equal(DnsProviderStatus.Success, result.Status);
        var set = Assert.Single(result.Sets);
        Assert.Equal((Apex, 300, false), (set.Key, set.Ttl, set.Unmanaged));
        Assert.Equal(["other=1"], set.Values);
    }

    [Fact]
    public async Task A_new_set_is_created_and_read_back()
    {
        using var zone = Create();
        Assert.Equal(DnsProviderStatus.Success, await Apply(zone, Add(Txt, null, "v=DMARC1; p=none")));
        var set = await Read(zone, Txt);
        Assert.Equal(["v=DMARC1; p=none"], set!.Values);
        Assert.Equal(3600, set.Ttl);
    }

    [Fact]
    public async Task A_set_that_appeared_meanwhile_is_not_overwritten()
    {
        using var zone = Create();
        zone.Seed(Txt, 300, "v=DMARC1; p=reject");
        Assert.Equal(DnsProviderStatus.Conflict, await Apply(zone, Add(Txt, null, "v=DMARC1; p=none")));
        Assert.Equal(["v=DMARC1; p=reject"], zone.Values(Txt));
    }

    [Fact]
    public async Task Adding_and_removing_values_keeps_the_others_and_the_ttl()
    {
        using var zone = Create();
        zone.Seed(Apex, 300, "google-site-verification=abc", "v=spf1 include:old.test ~all");
        var before = await Read(zone, Apex);
        Assert.Equal(DnsProviderStatus.Success, await Apply(zone, new(Apex, 3600, ["v=spf1 include:new.test ~all"],
            ["v=spf1 include:old.test ~all"], before)));
        var after = await Read(zone, Apex);
        Assert.Equal(["google-site-verification=abc", "v=spf1 include:new.test ~all"], after!.Values.Order());
        Assert.Equal(300, after.Ttl);
    }

    [Fact]
    public async Task Removing_the_last_value_removes_the_set()
    {
        using var zone = Create();
        zone.Seed(Txt, 300, "ours");
        Assert.Equal(DnsProviderStatus.Success, await Apply(zone, new(Txt, 3600, [], ["ours"], await Read(zone, Txt))));
        Assert.Null(zone.Values(Txt));
        Assert.Null(await Read(zone, Txt));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_set_changed_since_it_was_read_is_left_alone(bool removed)
    {
        using var zone = Create();
        zone.Seed(Apex, 300, "one");
        var before = await Read(zone, Apex);
        if (removed) zone.Seed(Apex, 300);
        else zone.Seed(Apex, 300, "one", "two");
        Assert.Equal(DnsProviderStatus.Conflict, await Apply(zone, Add(Apex, before, "three")));
        Assert.Equal(removed ? null : (string[])["one", "two"], zone.Values(Apex));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_change_made_while_writing_is_a_conflict(bool exists)
    {
        using var zone = Create();
        if (exists) zone.Seed(Apex, 300, "one");
        var before = await Read(zone, Apex);
        zone.Fail(ZoneFault.ChangedBeforeWrite);
        var status = await Apply(zone, Add(Apex, before, "three"));
        if (DetectsConcurrentAdditions)
        {
            Assert.Equal(DnsProviderStatus.Conflict, status);
            Assert.DoesNotContain("three", zone.Values(Apex)!);
            return;
        }
        // Without a condition to send, the other change must at least survive.
        Assert.Equal(DnsProviderStatus.Success, status);
        Assert.Equal(["somebody-else", "three"], zone.Values(Apex)!.Order());
    }

    [Fact]
    public async Task A_value_changed_while_it_is_being_replaced_is_a_conflict()
    {
        using var zone = Create();
        zone.Seed(Apex, 300, "one");
        var before = await Read(zone, Apex);
        zone.Fail(ZoneFault.ChangedBeforeWrite);
        Assert.Equal(DnsProviderStatus.Conflict, await Apply(zone, new(Apex, 3600, ["three"], ["one"], before)));
        Assert.DoesNotContain("three", zone.Values(Apex)!);
    }

    [Fact]
    public async Task Long_text_values_stay_one_value()
    {
        using var zone = Create();
        var key = new DnsRecordKey("s1._domainkey." + Zone, DnsRecordType.Txt);
        var value = "v=DKIM1; k=rsa; p=" + new string('A', 392);
        Assert.Equal(DnsProviderStatus.Success, await Apply(zone, Add(key, null, value)));
        Assert.Equal([value], (await Read(zone, key))!.Values);
    }

    [Fact]
    public async Task Mx_and_cname_values_are_read_and_mx_written()
    {
        using var zone = Create();
        var mx = new DnsRecordKey("bounce." + Zone, DnsRecordType.Mx);
        var cname = new DnsRecordKey("www." + Zone, DnsRecordType.Cname);
        zone.Seed(cname, 300, "host.other.test");
        Assert.Equal(DnsProviderStatus.Success, await Apply(zone, Add(mx, null, "10 mx.platform.test")));
        Assert.Equal(["10 mx.platform.test"], (await Read(zone, mx))!.Values);
        Assert.Equal(["host.other.test"], (await Read(zone, cname))!.Values);
    }

    [Fact]
    public async Task Service_records_of_mail_programs_are_written_replaced_and_removed()
    {
        using var zone = Create();
        var key = new DnsRecordKey("_imaps._tcp." + Zone, DnsRecordType.Srv);
        Assert.Equal(DnsProviderStatus.Success, await Apply(zone, Add(key, null, "0 1 993 imap.platform.test")));
        Assert.Equal(["0 1 993 imap.platform.test"], (await Read(zone, key))!.Values);
        Assert.Equal(["0 1 993 imap.platform.test"], zone.Values(key));
        // Targets are host names: their case does not matter.
        Assert.Equal(DnsProviderStatus.Success, await Apply(zone,
            new(key, 3600, ["0 1 993 mail.platform.test"], ["0 1 993 IMAP.platform.test"], await Read(zone, key))));
        Assert.Equal(["0 1 993 mail.platform.test"], zone.Values(key));
        Assert.Equal(DnsProviderStatus.Success, await Apply(zone,
            new(key, 3600, [], ["0 1 993 mail.platform.test"], await Read(zone, key))));
        Assert.Null(zone.Values(key));
    }

    [Fact]
    public async Task An_alias_or_routing_set_is_reported_and_never_written()
    {
        using var zone = Create();
        zone.SeedUnmanaged(Apex);
        var set = await Read(zone, Apex);
        Assert.True(set!.Unmanaged);
        Assert.Equal(DnsProviderStatus.Conflict, await Apply(zone, Add(Apex, set, "value")));
    }

    [Fact]
    public async Task A_failed_change_does_not_stop_the_others()
    {
        using var zone = Create();
        zone.Seed(Apex, 300, "there");
        var result = await zone.Provider.ApplyAsync([Add(Apex, null, "x"), Add(Txt, null, "y")], None);
        Assert.Equal([(Apex, DnsProviderStatus.Conflict), (Txt, DnsProviderStatus.Success)],
            result.Changes.Select(x => (x.Key, x.Status)));
        Assert.Equal(["y"], zone.Values(Txt));
    }

    [Theory]
    [InlineData(ZoneFault.Unauthorized, DnsProviderStatus.Unauthorized)]
    [InlineData(ZoneFault.Forbidden, DnsProviderStatus.Unauthorized)]
    [InlineData(ZoneFault.ZoneNotFound, DnsProviderStatus.ZoneNotFound)]
    [InlineData(ZoneFault.RateLimited, DnsProviderStatus.RateLimited)]
    [InlineData(ZoneFault.ServerError, DnsProviderStatus.Unavailable)]
    public async Task Failures_are_reported_without_writing(ZoneFault fault, DnsProviderStatus expected)
    {
        using var zone = Create();
        zone.Fail(fault);
        Assert.Equal(expected, (await zone.Provider.CheckAccessAsync(None)).Status);
        Assert.Equal(expected, (await zone.Provider.ReadAsync([Txt], None)).Status);
        Assert.Equal(expected, await Apply(zone, Add(Txt, null, "value")));
        Assert.Null(zone.Values(Txt));
    }

    [Fact]
    public async Task A_lost_answer_to_a_write_is_uncertain()
    {
        using var zone = Create();
        zone.Fail(ZoneFault.LostAnswerAfterWrite);
        Assert.Equal(DnsProviderStatus.Uncertain, await Apply(zone, Add(Txt, null, "value")));
        Assert.Equal(["value"], zone.Values(Txt));
    }
}

public sealed class InMemoryDnsZoneProviderContractTests : DnsZoneProviderContractTests
{
    protected override IZoneHarness Create(string zone, IReadOnlyList<string> nameServers) =>
        new InMemoryDnsZoneProvider(zone, nameServers);
}
