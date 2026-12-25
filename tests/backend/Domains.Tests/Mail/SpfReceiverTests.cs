using System.Net;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class SpfReceiverTests
{
    private static readonly IPAddress Client = IPAddress.Parse("192.0.2.3");

    private static Task<SpfVerdict> Evaluate(string domain, IPAddress address, params (string Name, DnsRecordType Type, string Value)[] zone) =>
        SpfAuthorization.EvaluateReceivedAsync(new(address, "mx.sender.test", "strong-bad+x@email.example.org", domain),
            (name, type, _) =>
            {
                var values = zone.Where(x => x.Name == name && x.Type == type).Select(x => x.Value).ToArray();
                return Task.FromResult<IReadOnlyList<string>?>(values.Contains("unavailable") ? null : values);
            }, CancellationToken.None);

    private static (string, DnsRecordType, string) Txt(string value, string name = "sender.test") => (name, DnsRecordType.Txt, value);

    [Theory]
    [InlineData("v=spf1 ip4:192.0.2.3 -all", SpfVerdict.Pass)]
    [InlineData("v=spf1 ip4:192.0.2.9 -all", SpfVerdict.Fail)]
    [InlineData("v=spf1 ip4:192.0.2.9 ~all", SpfVerdict.SoftFail)]
    [InlineData("v=spf1 ip4:192.0.2.9 ?all", SpfVerdict.Neutral)]
    [InlineData("v=spf1 ip4:192.0.2.9", SpfVerdict.Neutral)]
    public async Task Qualifiers_keep_their_meaning(string record, SpfVerdict expected) =>
        Assert.Equal(expected, await Evaluate("sender.test", Client, Txt(record)));

    [Fact]
    public async Task Macros_and_exists_are_evaluated()
    {
        // RFC 7208 section 7.4.
        Assert.Equal(SpfVerdict.Pass, await Evaluate("sender.test", Client, Txt("v=spf1 exists:%{ir}.%{l1r+-}._spf.%{d} -all"),
            ("3.2.0.192.strong._spf.sender.test", DnsRecordType.A, "127.0.0.2")));
        Assert.Equal(SpfVerdict.Pass, await Evaluate("sender.test", Client, Txt("v=spf1 include:%{d2}.lists.%{o} -all"),
            Txt("v=spf1 +all", "sender.test.lists.email.example.org")));
        Assert.Equal(SpfVerdict.PermanentError, await Evaluate("sender.test", Client, Txt("v=spf1 exists:%{z}.x -all")));
    }

    [Fact]
    public async Task Lookups_and_void_lookups_are_bounded()
    {
        Assert.Equal(SpfVerdict.PermanentError, await Evaluate("sender.test", Client,
            Txt("v=spf1 a:x1.test a:x2.test a:x3.test +all")));
        Assert.Equal(SpfVerdict.Pass, await Evaluate("sender.test", Client, Txt("v=spf1 a:x1.test a:x2.test +all")));
        Assert.Equal(SpfVerdict.TemporaryError, await Evaluate("sender.test", Client, Txt("unavailable")));
        Assert.Equal(SpfVerdict.None, await Evaluate("sender.test", Client));
    }
}
