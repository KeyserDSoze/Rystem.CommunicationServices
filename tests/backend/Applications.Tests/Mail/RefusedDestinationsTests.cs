using System.Net;
using Rystem.CommunicationServices.Business.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>The installation's own public names and addresses, which no webhook may lead to (003-FR-018).</summary>
public sealed class RefusedDestinationsTests
{
    private static CancellationToken Ct => CancellationToken.None;

    private sealed class Clock : TimeProvider
    {
        public long Seconds;
        public override long GetTimestamp() => Seconds * TimestampFrequency;
    }

    private static Task<bool> LeadsAsync(RefusedDestinations refused, params string[] addresses) =>
        refused.AnyAsync(addresses.Select(IPAddress.Parse).ToArray(), Ct);

    [Fact]
    public async Task Listed_names_addresses_and_ranges_are_refused()
    {
        var refused = RefusedDestinations.Parse(
            " Portal.Example.com., 203.0.114.7 ,198.51.101.0/24, 2a00:1450::1 ", new FakeHostResolver());

        Assert.True(refused.Name("portal.example.com"));
        Assert.True(refused.Name("PORTAL.example.com"));
        Assert.False(refused.Name("other.example.com"));
        Assert.False(refused.Name("hooks.portal.example.com"));
        Assert.True(await LeadsAsync(refused, "93.184.215.14", "203.0.114.7"));
        Assert.True(await LeadsAsync(refused, "198.51.101.200"));
        Assert.True(await LeadsAsync(refused, "::ffff:203.0.114.7"));
        Assert.True(await LeadsAsync(refused, "2a00:1450::1"));
        Assert.False(await LeadsAsync(refused, "203.0.114.8", "2a00:1450::2"));
    }

    [Fact]
    public async Task Where_a_listed_name_leads_is_refused_too_and_looked_up_at_most_once_a_minute()
    {
        var resolver = new FakeHostResolver();
        resolver.Records["portal.example.com"] = ["93.184.215.20"];
        var clock = new Clock();
        var refused = RefusedDestinations.Parse("portal.example.com,gone.example.com", resolver, clock);

        Assert.True(await LeadsAsync(refused, "93.184.215.20"));
        resolver.Records["portal.example.com"] = ["93.184.215.21"];
        clock.Seconds = 59;
        Assert.True(await LeadsAsync(refused, "93.184.215.20"));
        Assert.Equal(2, resolver.Asked.Count);
        clock.Seconds = 61;
        Assert.True(await LeadsAsync(refused, "93.184.215.21"));
        Assert.False(await LeadsAsync(refused, "93.184.215.20"));
        Assert.Equal(4, resolver.Asked.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" , ")]
    public async Task Nothing_listed_refuses_nothing_and_looks_nothing_up(string? text)
    {
        var resolver = new FakeHostResolver();
        var refused = RefusedDestinations.Parse(text, resolver);

        Assert.False(refused.Name("hooks.example.com"));
        Assert.False(await LeadsAsync(refused, "93.184.215.14"));
        Assert.Empty(resolver.Asked);
    }

    [Theory]
    [InlineData("https://portal.example.com")]
    [InlineData("portal.example.com:443")]
    [InlineData("10.0.0.0/33")]
    [InlineData("portal.example.com;api.example.com")]
    public void An_entry_that_is_neither_a_name_nor_an_address_is_not_accepted(string text) =>
        Assert.Throws<InvalidOperationException>(() => RefusedDestinations.Parse(text, new FakeHostResolver()));
}
