using System.Net;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class DnsLookupTests : IDisposable
{
    private readonly LoopbackDns server = new();
    private DnsDomainResolver Resolver => new(server.Endpoint);
    public void Dispose() => server.Dispose();

    private Task<DnsLookupResult> Lookup(string name, DnsRecordType type) =>
        Resolver.LookupAsync(name, type, CancellationToken.None);

    private void Serve(params LoopbackRecord[] records) =>
        server.Answer = (name, type, _) => new(records.Where(x => x.Owner == name && (x.Type == type || x.Type == 5)).ToArray());

    [Theory]
    [InlineData(DnsRecordType.A, "192.0.2.7")]
    [InlineData(DnsRecordType.Aaaa, "2001:db8::7")]
    [InlineData(DnsRecordType.Cname, "target.example.test")]
    [InlineData(DnsRecordType.Txt, "v=spf1 include:spf.example.test ~all")]
    [InlineData(DnsRecordType.Ns, "ns1.example.test")]
    [InlineData(DnsRecordType.Ptr, "host.example.test")]
    public async Task Each_type_is_read_at_the_asked_name(DnsRecordType type, string expected)
    {
        Serve(type switch
        {
            DnsRecordType.A => LoopbackRecord.A("name.example.test", expected),
            DnsRecordType.Aaaa => LoopbackRecord.Aaaa("name.example.test", expected),
            DnsRecordType.Cname => LoopbackRecord.Cname("name.example.test", "Target.Example.test"),
            DnsRecordType.Txt => LoopbackRecord.Txt("name.example.test", expected[..10], expected[10..]),
            DnsRecordType.Ns => LoopbackRecord.Ns("name.example.test", expected),
            _ => LoopbackRecord.Ptr("name.example.test", expected)
        });
        var result = await Lookup("Name.Example.TEST.", type);
        Assert.Equal(DnsLookupStatus.Ok, result.Status);
        var answer = Assert.Single(result.Answers);
        Assert.Equal((expected, 300, (int?)null), (answer.Value, answer.Ttl, answer.Preference));
        Assert.Equal("name.example.test", result.CanonicalName);
        Assert.False(result.Authenticated);
    }

    [Fact]
    public async Task Mx_answers_keep_the_preference_and_the_null_exchange()
    {
        Serve(LoopbackRecord.Mx("example.test", 20, "mx2.example.test"), LoopbackRecord.Mx("example.test", 10, "mx1.example.test"));
        var result = await Lookup("example.test", DnsRecordType.Mx);
        Assert.Equal(new (string, int?)[] { ("mx2.example.test", 20), ("mx1.example.test", 10) },
            result.Answers.Select(x => (x.Value, x.Preference)));
        Serve(LoopbackRecord.Mx("example.test", 0, "."));
        Assert.Equal(".", Assert.Single((await Lookup("example.test", DnsRecordType.Mx)).Answers).Value);
    }

    [Fact]
    public async Task Service_answers_are_read_as_they_are_published()
    {
        Serve(LoopbackRecord.Srv("_imaps._tcp.example.test", 0, 1, 993, "IMAP.platform.test"));
        var result = await Lookup("_imaps._tcp.example.test", DnsRecordType.Srv);
        Assert.Equal("0 1 993 imap.platform.test", Assert.Single(result.Answers).Value);
    }

    [Fact]
    public async Task Cnames_are_followed_within_the_response_and_by_asking_again()
    {
        server.Answer = (name, _, _) => name switch
        {
            "a.example.test" => new([LoopbackRecord.Cname("a.example.test", "b.example.test"),
                LoopbackRecord.Cname("b.example.test", "c.example.test"),
                LoopbackRecord.Txt("unrelated.example.test", "not on the chain")]),
            "c.example.test" => new([LoopbackRecord.Txt("c.example.test", "value")]),
            _ => new([], 3)
        };
        var result = await Lookup("a.example.test", DnsRecordType.Txt);
        Assert.Equal((DnsLookupStatus.Ok, "c.example.test"), (result.Status, result.CanonicalName));
        Assert.Equal("value", Assert.Single(result.Answers).Value);
        Assert.Equal(new[] { "a.example.test", "c.example.test" }, server.Questions.Select(x => x.Name));
    }

    [Fact]
    public async Task A_cname_query_does_not_follow()
    {
        server.Answer = (_, _, _) => new([LoopbackRecord.Cname("a.example.test", "b.example.test"),
            LoopbackRecord.Cname("b.example.test", "c.example.test")]);
        var result = await Lookup("a.example.test", DnsRecordType.Cname);
        Assert.Equal("b.example.test", Assert.Single(result.Answers).Value);
        Assert.Equal("a.example.test", result.CanonicalName);
    }

    [Theory]
    [InlineData(8, DnsLookupStatus.Ok)]
    [InlineData(9, DnsLookupStatus.Unavailable)]
    public async Task The_cname_chain_is_bounded(int hops, DnsLookupStatus expected)
    {
        server.Answer = (name, _, _) =>
        {
            var index = int.Parse(name.Split('.')[0][1..]);
            return index == hops ? new([LoopbackRecord.Txt(name, "end")])
                : new([LoopbackRecord.Cname(name, $"h{index + 1}.example.test")]);
        };
        Assert.Equal(expected, (await Lookup("h0.example.test", DnsRecordType.Txt)).Status);
        Assert.True(server.Questions.Count <= 9);
    }

    [Fact]
    public async Task A_cname_loop_is_unavailable()
    {
        server.Answer = (name, _, _) => new([LoopbackRecord.Cname(name, name == "a.example.test" ? "b.example.test" : "a.example.test")]);
        Assert.Equal(DnsLookupStatus.Unavailable, (await Lookup("a.example.test", DnsRecordType.Txt)).Status);
    }

    [Theory]
    [InlineData(0, DnsLookupStatus.NoData)]
    [InlineData(3, DnsLookupStatus.NxDomain)]
    [InlineData(2, DnsLookupStatus.Unavailable)]
    [InlineData(5, DnsLookupStatus.Unavailable)]
    public async Task Absence_and_failure_are_told_apart(int rcode, DnsLookupStatus expected)
    {
        server.Answer = (_, _, _) => new([], rcode);
        var result = await Lookup("example.test", DnsRecordType.Txt);
        Assert.Equal(expected, result.Status);
        Assert.Empty(result.Answers);
    }

    [Fact]
    public async Task A_missing_cname_target_is_reported_with_its_name()
    {
        server.Answer = (_, _, _) => new([LoopbackRecord.Cname("a.example.test", "gone.example.test")], 3);
        var result = await Lookup("a.example.test", DnsRecordType.Txt);
        Assert.Equal((DnsLookupStatus.NxDomain, "gone.example.test"), (result.Status, result.CanonicalName));
    }

    [Fact]
    public async Task No_answer_in_time_is_unavailable()
    {
        server.Answer = (_, _, _) => new([], Silent: true);
        Assert.Equal(DnsLookupStatus.Unavailable, (await Lookup("example.test", DnsRecordType.Txt)).Status);
    }

    [Fact]
    public async Task Truncation_falls_back_to_tcp_and_stays_unavailable_when_tcp_is_truncated_too()
    {
        server.Answer = (name, _, tcp) => tcp ? new([LoopbackRecord.Txt(name, "over tcp")]) : new([], Truncated: true);
        Assert.Equal("over tcp", Assert.Single((await Lookup("example.test", DnsRecordType.Txt)).Answers).Value);
        server.Answer = (_, _, _) => new([], Truncated: true);
        Assert.Equal(DnsLookupStatus.Unavailable, (await Lookup("example.test", DnsRecordType.Txt)).Status);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public async Task Authenticated_reports_ad_without_cd_and_never_filters(bool ad, bool cd, bool authenticated)
    {
        server.Answer = (name, _, _) => new([LoopbackRecord.Txt(name, "value")], Ad: ad, Cd: cd);
        var result = await new DnsDomainResolver(server.Endpoint, true).LookupAsync("example.test", DnsRecordType.Txt, default);
        Assert.Equal((DnsLookupStatus.Ok, authenticated), (result.Status, result.Authenticated));
    }

    [Fact]
    public async Task One_unauthenticated_hop_makes_the_whole_answer_unauthenticated()
    {
        server.Answer = (name, _, _) => name == "a.example.test"
            ? new([LoopbackRecord.Cname(name, "b.example.test")], Ad: true)
            : new([LoopbackRecord.Txt(name, "value")]);
        var result = await Lookup("a.example.test", DnsRecordType.Txt);
        Assert.Equal((DnsLookupStatus.Ok, false), (result.Status, result.Authenticated));
    }

    [Theory]
    [InlineData("")]
    [InlineData("a..b")]
    [InlineData("has space.test")]
    [InlineData("caffè.test")]
    public async Task Unusable_names_are_refused_without_a_query(string name)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Lookup(name, DnsRecordType.Txt));
        Assert.Empty(server.Questions);
    }

    [Fact]
    public async Task Types_of_later_features_are_not_offered_yet() =>
        await Assert.ThrowsAsync<NotSupportedException>(() => Lookup("example.test", DnsRecordType.Tlsa));

    [Theory]
    [InlineData("192.0.2.7", "7.2.0.192.in-addr.arpa")]
    [InlineData("::ffff:192.0.2.7", "7.2.0.192.in-addr.arpa")]
    [InlineData("2001:db8::1", "1.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.8.b.d.0.1.0.0.2.ip6.arpa")]
    public void Ptr_names_are_built_from_addresses(string address, string expected) =>
        Assert.Equal(expected, ReverseDnsName.For(IPAddress.Parse(address)));
}
