using System.Net;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class SpfAuthorizationTests
{
    private static readonly IPAddress Ours = IPAddress.Parse("198.51.100.7");

    private static Task<SpfVerdict> Evaluate(IPAddress address, params (string Name, DnsRecordType Type, string Value)[] zone) =>
        SpfAuthorization.EvaluateAsync("spf.platform.test", address, (name, type, _) =>
        {
            var values = zone.Where(x => x.Name == name && x.Type == type).Select(x => x.Value).ToArray();
            return Task.FromResult<IReadOnlyList<string>?>(values.Contains("unavailable") ? null : values);
        }, CancellationToken.None);

    private static (string, DnsRecordType, string) Txt(string value, string name = "spf.platform.test") => (name, DnsRecordType.Txt, value);

    [Theory]
    [InlineData("v=spf1 ip4:198.51.100.7 -all", SpfVerdict.Pass)]
    [InlineData("v=spf1 ip4:198.51.100.0/24 -all", SpfVerdict.Pass)]
    [InlineData("v=spf1 ip4:198.51.100.8 -all", SpfVerdict.Fail)]
    [InlineData("v=spf1 ip4:198.51.100.8 ~all", SpfVerdict.Fail)]
    [InlineData("v=spf1 -ip4:198.51.100.7 +all", SpfVerdict.Fail)]
    [InlineData("v=spf1 ?ip4:198.51.100.7", SpfVerdict.Fail)]
    public async Task The_first_matching_mechanism_decides(string record, SpfVerdict expected) =>
        Assert.Equal(expected, await Evaluate(Ours, Txt(record)));

    [Fact]
    public async Task Includes_a_mx_redirect_and_ipv6_are_followed()
    {
        Assert.Equal(SpfVerdict.Pass, await Evaluate(Ours, Txt("v=spf1 include:ips.platform.test -all"),
            Txt("v=spf1 ip4:198.51.100.7 -all", "ips.platform.test")));
        Assert.Equal(SpfVerdict.Pass, await Evaluate(Ours, Txt("v=spf1 a:out.platform.test -all"),
            ("out.platform.test", DnsRecordType.A, "198.51.100.7")));
        Assert.Equal(SpfVerdict.Pass, await Evaluate(Ours, Txt("v=spf1 mx -all"),
            ("spf.platform.test", DnsRecordType.Mx, "mail.platform.test"), ("mail.platform.test", DnsRecordType.A, "198.51.100.7")));
        Assert.Equal(SpfVerdict.Pass, await Evaluate(Ours, Txt("v=spf1 redirect=other.test"),
            Txt("v=spf1 ip4:198.51.100.7 -all", "other.test")));
        Assert.Equal(SpfVerdict.Pass, await Evaluate(IPAddress.Parse("2001:db8::7"), Txt("v=spf1 ip6:2001:db8::/64 -all")));
    }

    [Fact]
    public async Task What_cannot_be_evaluated_is_never_a_pass()
    {
        Assert.Equal(SpfVerdict.None, await Evaluate(Ours, Txt("something else")));
        Assert.Equal(SpfVerdict.TemporaryError, await Evaluate(Ours, Txt("unavailable")));
        Assert.Equal(SpfVerdict.PermanentError, await Evaluate(Ours, Txt("v=spf1 ip4:198.51.100.7 -all"), Txt("v=spf1 -all")));
        Assert.Equal(SpfVerdict.PermanentError, await Evaluate(Ours, Txt("v=spf1 exists:%{i}.x.test -all")));
        // A loop stops at the ten lookups of RFC 7208.
        Assert.Equal(SpfVerdict.PermanentError, await Evaluate(Ours, Txt("v=spf1 include:spf.platform.test -all")));
    }
}
