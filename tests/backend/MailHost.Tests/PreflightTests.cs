using System.Net;
using System.Net.Sockets;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.MailHost.Delivery;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests;

/// <summary>The seven checks of a sending address (002-AC-13, FR-047), each with what makes it fail.</summary>
public sealed class PreflightTests
{
    private const string Public = "93.184.215.14", Reverse = "14.215.184.93.in-addr.arpa", Ehlo = "out.platform.test";
    private const string Listing = "14.215.184.93.bl.test";

    private sealed class Outside : IPreflightEnvironment
    {
        public IPAddress? Egress { get; set; } = IPAddress.Parse(Public);
        public bool Signs { get; set; } = true;
        public Task<IPAddress?> EgressAddressAsync(IPAddress local, CancellationToken ct) => Task.FromResult(Egress);
        public Task<bool> CanSignAsync(SigningSample sample, CancellationToken ct) => Task.FromResult(Signs);
    }

    private static FakeDns Published() => new FakeDns()
        .Mx("probe.test", 10, "localhost").A("localhost", "127.0.0.1")
        .Ptr(Reverse, Ehlo).A(Ehlo, Public)
        .A("mx.platform.test", "127.0.0.1")
        .Txt("spf.platform.test", "v=spf1 ip4:93.184.215.14 -all");

    private static PreflightAssignment Assignment() => new(Guid.NewGuid(), 1, 1, IPAddress.Parse(Public),
        IPAddress.Loopback, Ehlo, true, "mx.platform.test", "spf.platform.test", "bounce", ["probe.test"], ["bl.test"],
        new(Guid.NewGuid(), Guid.NewGuid(), "mail.test"));

    private static async Task<IReadOnlyList<PreflightResult>> RunAsync(int port, FakeDns? dns = null,
        Outside? outside = null, PreflightAssignment? assignment = null, bool lab = true, List<string>? connected = null)
    {
        SocketConnect? recorded = connected is null ? null : (_, remote, _) =>
        {
            connected.Add(remote.ToString());
            throw new SocketException((int)SocketError.ConnectionRefused);
        };
        var network = new DirectNetwork(port, lab, [], DirectHarness.Quick);
        return await new PreflightRunner(dns ?? Published(), network, outside ?? new(), recorded)
            .RunAsync(assignment ?? Assignment(), CancellationToken.None);
    }

    private static (PreflightOutcome, string) Of(IReadOnlyList<PreflightResult> results, PreflightCheck check)
    {
        var result = Assert.Single(results, x => x.Check == check);
        return (result.Outcome, result.Code);
    }

    [Fact]
    public async Task An_address_with_everything_in_place_passes_the_seven_checks()
    {
        await using var peer = new FakeSmtpPeer();
        var results = await RunAsync(peer.Port);

        Assert.Equal(
            [
                (PreflightCheck.OutboundPort, "greeted"), (PreflightCheck.EgressAddress, "address_confirmed"),
                (PreflightCheck.ReverseDns, "matches"), (PreflightCheck.Blocklist, "not_listed"),
                (PreflightCheck.BounceHost, "accepted"), (PreflightCheck.Spf, "authorized"), (PreflightCheck.Keys, "signed")
            ], results.Select(x => (x.Check, x.Code)));
        Assert.True(PreflightRules.Passed(results));
        Assert.Contains($"EHLO {Ehlo}", peer.Commands);
        Assert.Contains("MAIL FROM:<>", peer.Commands);
        Assert.Contains("RCPT TO:<b+00000000000000000000000000000000@bounce.mx.platform.test>", peer.Commands);
        Assert.Contains("RSET", peer.Commands);
        Assert.DoesNotContain("DATA", peer.Commands);
    }

    [Fact]
    public async Task A_refused_greeting_means_the_outbound_port_does_not_work()
    {
        await using var peer = new FakeSmtpPeer();
        peer.Replies["GREETING"] = "554 5.7.1 Not from you";
        Assert.Equal((PreflightOutcome.Failed, "port_blocked"), Of(await RunAsync(peer.Port), PreflightCheck.OutboundPort));
    }

    [Fact]
    public async Task A_silent_port_is_given_up()
    {
        await using var peer = new FakeSmtpPeer { Stall = PeerDrop.Greeting };
        Assert.Equal((PreflightOutcome.Failed, "port_blocked"), Of(await RunAsync(peer.Port), PreflightCheck.OutboundPort));
    }

    [Theory]
    [InlineData("no-probe", PreflightCheck.OutboundPort, PreflightOutcome.Inconclusive, "no_probe_domain")]
    [InlineData("probe-unavailable", PreflightCheck.OutboundPort, PreflightOutcome.Inconclusive, "dns_unavailable")]
    [InlineData("egress-differs", PreflightCheck.EgressAddress, PreflightOutcome.Failed, "egress_differs")]
    [InlineData("egress-unknown", PreflightCheck.EgressAddress, PreflightOutcome.Inconclusive, "egress_unknown")]
    [InlineData("not-static", PreflightCheck.EgressAddress, PreflightOutcome.Failed, "static_not_confirmed")]
    [InlineData("ptr-missing", PreflightCheck.ReverseDns, PreflightOutcome.Failed, "ptr_missing")]
    [InlineData("ptr-other", PreflightCheck.ReverseDns, PreflightOutcome.Failed, "ptr_differs")]
    [InlineData("forward-other", PreflightCheck.ReverseDns, PreflightOutcome.Failed, "ehlo_differs")]
    [InlineData("ptr-unavailable", PreflightCheck.ReverseDns, PreflightOutcome.Inconclusive, "dns_unavailable")]
    [InlineData("listed", PreflightCheck.Blocklist, PreflightOutcome.Failed, "listed")]
    [InlineData("list-refuses", PreflightCheck.Blocklist, PreflightOutcome.Inconclusive, "blocklist_refused")]
    [InlineData("list-unavailable", PreflightCheck.Blocklist, PreflightOutcome.Inconclusive, "blocklist_unavailable")]
    [InlineData("no-bounce-host", PreflightCheck.BounceHost, PreflightOutcome.Failed, "bounce_host_missing")]
    [InlineData("bounce-without-address", PreflightCheck.BounceHost, PreflightOutcome.Failed, "bounce_unreachable")]
    [InlineData("no-include", PreflightCheck.Spf, PreflightOutcome.Failed, "spf_include_missing")]
    [InlineData("no-spf", PreflightCheck.Spf, PreflightOutcome.Failed, "no_spf_record")]
    [InlineData("spf-other", PreflightCheck.Spf, PreflightOutcome.Failed, "not_authorized")]
    [InlineData("spf-macro", PreflightCheck.Spf, PreflightOutcome.Failed, "spf_invalid")]
    [InlineData("spf-unavailable", PreflightCheck.Spf, PreflightOutcome.Inconclusive, "dns_unavailable")]
    [InlineData("cannot-sign", PreflightCheck.Keys, PreflightOutcome.Failed, "cannot_sign")]
    [InlineData("no-key", PreflightCheck.Keys, PreflightOutcome.Passed, "no_key_yet")]
    public async Task Each_check_fails_for_its_own_reason(string fault, PreflightCheck check, PreflightOutcome outcome,
        string code)
    {
        await using var peer = new FakeSmtpPeer();
        var dns = Published();
        var outside = new Outside();
        var assignment = Assignment();
        switch (fault)
        {
            case "no-probe": assignment = assignment with { ProbeDomains = [] }; break;
            case "probe-unavailable": dns.Unavailable.Add(("probe.test", DnsRecordType.Mx)); break;
            case "egress-differs": outside.Egress = IPAddress.Parse("93.184.215.15"); break;
            case "egress-unknown": outside.Egress = null; break;
            case "not-static": assignment = assignment with { StaticConfirmed = false }; break;
            case "ptr-missing": dns.Remove(Reverse, DnsRecordType.Ptr); break;
            case "ptr-other": dns.Remove(Reverse, DnsRecordType.Ptr); dns.Ptr(Reverse, "other.example"); break;
            case "forward-other": dns.Remove(Ehlo, DnsRecordType.A); dns.A(Ehlo, "93.184.215.15"); break;
            case "ptr-unavailable": dns.Unavailable.Add((Reverse, DnsRecordType.Ptr)); break;
            case "listed": dns.A(Listing, "127.0.0.2"); break;
            case "list-refuses": dns.A(Listing, "127.255.255.254"); break;
            case "list-unavailable": dns.Unavailable.Add((Listing, DnsRecordType.A)); break;
            case "no-bounce-host": assignment = assignment with { BounceHost = null }; break;
            case "bounce-without-address": dns.Remove("mx.platform.test", DnsRecordType.A); break;
            case "no-include": assignment = assignment with { SpfInclude = null }; break;
            case "no-spf": dns.Remove("spf.platform.test", DnsRecordType.Txt); break;
            case "spf-other":
                dns.Remove("spf.platform.test", DnsRecordType.Txt);
                dns.Txt("spf.platform.test", "v=spf1 ip4:93.184.215.15 -all");
                break;
            case "spf-macro":
                dns.Remove("spf.platform.test", DnsRecordType.Txt);
                dns.Txt("spf.platform.test", "v=spf1 exists:%{i}.example -all");
                break;
            case "spf-unavailable": dns.Unavailable.Add(("spf.platform.test", DnsRecordType.Txt)); break;
            case "cannot-sign": outside.Signs = false; break;
            default: assignment = assignment with { Signing = null }; break;
        }

        var results = await RunAsync(peer.Port, dns, outside, assignment);

        Assert.Equal((outcome, code), Of(results, check));
        Assert.Equal(outcome == PreflightOutcome.Passed, PreflightRules.Passed(results));
    }

    [Fact]
    public async Task A_bounce_host_that_refuses_the_recipient_fails_its_check()
    {
        await using var peer = new FakeSmtpPeer();
        peer.Replies["RCPT"] = "550 5.1.1 Unknown";
        Assert.Equal((PreflightOutcome.Failed, "bounce_refused"), Of(await RunAsync(peer.Port), PreflightCheck.BounceHost));
    }

    [Fact]
    public async Task Without_the_lab_setting_private_hosts_are_not_contacted()
    {
        var connected = new List<string>();
        var results = await RunAsync(25, lab: false, connected: connected);

        Assert.Equal((PreflightOutcome.Failed, "port_blocked"), Of(results, PreflightCheck.OutboundPort));
        Assert.Equal((PreflightOutcome.Failed, "bounce_unreachable"), Of(results, PreflightCheck.BounceHost));
        Assert.Empty(connected);
    }

    [Fact]
    public async Task Without_the_lab_setting_a_private_public_address_is_not_one()
    {
        var assignment = Assignment() with { PublicAddress = IPAddress.Parse("10.0.0.7") };
        var outside = new Outside { Egress = IPAddress.Parse("10.0.0.7") };
        var results = await RunAsync(25, outside: outside, assignment: assignment, lab: false, connected: []);

        Assert.Equal((PreflightOutcome.Failed, "not_public"), Of(results, PreflightCheck.EgressAddress));
    }

    [Fact]
    public async Task The_bounce_host_may_be_the_delivery_host_itself()
    {
        var dns = Published();
        dns.Remove("mx.platform.test", DnsRecordType.A);
        dns.A("mx.platform.test", Public);
        var connected = new List<string>();

        await RunAsync(25, dns, lab: false, connected: connected);

        Assert.Equal([Public + ":25"], connected);
    }
}
