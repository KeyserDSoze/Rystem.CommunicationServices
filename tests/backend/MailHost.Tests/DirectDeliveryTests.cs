using System.Net;
using System.Net.Sockets;
using System.Text;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.MailHost.Tests;

/// <summary>Sessions with the mail hosts of a recipient domain (002-AC-06, AC-07, AC-08, FR-021, FR-022, FR-025).</summary>
[Collection("DKIM signing")]
public sealed class DirectDeliveryTests
{
    private const string Second = "127.0.0.2";

    private static RecipientOutcome Only(DeliveryResult result) => Assert.Single(result.Recipients);

    private static (RecipientState, int?, string?) Reply(DeliveryResult result) =>
        (Only(result).State, Only(result).Code, Only(result).EnhancedStatus);

    [Fact]
    public async Task The_return_path_identifies_the_message_and_the_host_greets_as_its_address()
    {
        await using var peer = new FakeSmtpPeer { OfferDsn = true };
        var harness = new DirectHarness();
        var result = await harness.DeliverAsync(peer.Port);

        Assert.True(result.HandedOff);
        Assert.Equal((RecipientState.Accepted, 250, "2.0.0"), Reply(result));
        Assert.Equal("EHLO out.platform.test", peer.Commands[0]);
        var mail = Assert.Single(peer.Commands, x => x.StartsWith("MAIL FROM:", StringComparison.Ordinal));
        Assert.StartsWith($"MAIL FROM:<b+{harness.Token:N}@bounce.mail.test>", mail, StringComparison.Ordinal);
        Assert.Contains($"ENVID={harness.Token:N}", mail, StringComparison.Ordinal);
        var recipient = Assert.Single(peer.Commands, x => x.StartsWith("RCPT TO:<first@example.org>", StringComparison.Ordinal));
        Assert.Contains("NOTIFY=FAILURE,DELAY", recipient, StringComparison.Ordinal);
        Assert.DoesNotContain(peer.Commands, x => x.StartsWith("AUTH", StringComparison.Ordinal));
        var sent = Encoding.ASCII.GetString(Assert.Single(peer.Messages));
        Assert.Contains("DKIM-Signature:", sent, StringComparison.Ordinal);
        Assert.DoesNotContain(harness.Token.ToString("N"), sent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_next_host_is_tried_when_the_preferred_one_refuses_and_the_message_is_sent_once()
    {
        await using var peer = new FakeSmtpPeer();
        var harness = new DirectHarness();
        harness.Dns.Remove("example.org", DnsRecordType.Mx);
        harness.Dns.Mx("example.org", 20, "localhost").Mx("example.org", 10, "mx1.example.org").A("mx1.example.org", Second);

        var result = await harness.DeliverAsync(peer.Port);

        Assert.Equal(RecipientState.Accepted, Only(result).State);
        Assert.Single(peer.Messages);
        Assert.Equal(1, harness.Fences);
    }

    [Fact]
    public async Task A_host_that_greets_with_a_refusal_is_skipped()
    {
        await using var refusing = new FakeSmtpPeer(listen: IPAddress.Parse(Second));
        refusing.Replies["GREETING"] = "421 4.7.0 Try later";
        await using var peer = new FakeSmtpPeer(port: refusing.Port);
        var harness = new DirectHarness();
        harness.Dns.Mx("example.org", 5, "mx1.example.org").A("mx1.example.org", Second);

        var result = await harness.DeliverAsync(peer.Port);

        Assert.Equal(RecipientState.Accepted, Only(result).State);
        Assert.Equal(1, refusing.Connections);
        Assert.Single(peer.Messages);
    }

    [Fact]
    public async Task Once_the_handoff_began_no_other_host_is_tried()
    {
        await using var first = new FakeSmtpPeer(listen: IPAddress.Parse(Second));
        first.Replies["MAIL"] = "451 4.3.0 Later";
        await using var other = new FakeSmtpPeer(port: first.Port);
        var harness = new DirectHarness();
        harness.Dns.Mx("example.org", 5, "mx1.example.org").A("mx1.example.org", Second);

        var result = await harness.DeliverAsync(other.Port);

        Assert.Equal((RecipientState.Deferred, 451, "4.3.0"), Reply(result));
        Assert.True(result.HandedOff);
        Assert.Equal(1, harness.Fences);
        Assert.Equal(0, other.Connections);
    }

    [Theory]
    [InlineData(false, TlsLevel.Unverified)]
    [InlineData(true, TlsLevel.Verified)]
    public async Task Encryption_is_used_when_offered_whether_or_not_the_certificate_is_trusted(bool trusted, TlsLevel level)
    {
        await using var peer = new FakeSmtpPeer();
        var result = await new DirectHarness().DeliverAsync(peer.Port, trust: trusted ? peer.Trust : null);

        Assert.Equal((RecipientState.Accepted, level), (Only(result).State, result.Tls));
        Assert.Contains("STARTTLS", peer.Commands);
    }

    [Fact]
    public async Task A_host_without_encryption_receives_in_clear_text_and_that_is_recorded()
    {
        await using var peer = new FakeSmtpPeer { OfferStartTls = false };
        var result = await new DirectHarness().DeliverAsync(peer.Port);

        Assert.Equal((RecipientState.Accepted, TlsLevel.None), (Only(result).State, result.Tls));
    }

    [Theory]
    [InlineData("454 4.7.0 TLS not available")]
    [InlineData(null)]
    public async Task A_failed_upgrade_is_followed_by_one_clear_text_session(string? reply)
    {
        await using var peer = new FakeSmtpPeer();
        // Without a reply the connection closes during the upgrade.
        if (reply is null) peer.Drop = PeerDrop.StartTls; else peer.Replies["STARTTLS"] = reply;

        var result = await new DirectHarness().DeliverAsync(peer.Port);

        Assert.Equal((RecipientState.Accepted, TlsLevel.None), (Only(result).State, result.Tls));
        Assert.Equal(2, peer.Connections);
        Assert.Single(peer.Messages);
    }

    [Fact]
    public async Task Data_sent_before_the_encryption_started_is_refused_without_falling_back()
    {
        await using var peer = new FakeSmtpPeer();
        peer.Replies["STARTTLS"] = "220 2.0.0 Ready\r\n250 injected.example";

        var harness = new DirectHarness();
        var result = await harness.DeliverAsync(peer.Port);

        Assert.Equal((false, RecipientState.Deferred, "tls_failed"), (result.HandedOff, Only(result).State, result.Reason));
        Assert.Equal(1, peer.Connections);
        Assert.Equal(0, harness.Fences);
    }

    [Theory]
    [InlineData("GREETING")]
    [InlineData("EHLO")]
    public async Task A_reply_without_end_is_cut_off(string command)
    {
        await using var peer = new FakeSmtpPeer();
        var code = command == "GREETING" ? "220" : "250";
        peer.Replies[command] = string.Join("\r\n", Enumerable.Range(0, 3000).Select(_ => code + "-" + new string('x', 60)))
            + "\r\n" + code + " done";

        var harness = new DirectHarness();
        var result = await harness.DeliverAsync(peer.Port);

        Assert.Equal((RecipientState.Deferred, "reply_too_large"), (Only(result).State, result.Reason));
        Assert.Equal(0, harness.Fences);
    }

    [Theory]
    [InlineData("451 4.3.0 Later", RecipientState.Deferred, 451, "4.3.0", false)]
    [InlineData("550 5.1.1 No such user", RecipientState.Rejected, 550, "5.1.1", false)]
    [InlineData("554 5.7.1 Refused", RecipientState.Rejected, 554, "5.7.1", false)]
    [InlineData("421 4.3.2 Busy", RecipientState.Deferred, 421, "4.3.2", true)]
    [InlineData("450 4.7.1 Slow down", RecipientState.Deferred, 450, "4.7.1", true)]
    public async Task The_recipient_reply_decides_the_outcome(string reply, RecipientState state, int code, string enhanced,
        bool throttled)
    {
        await using var peer = new FakeSmtpPeer();
        peer.Replies["RCPT"] = reply;

        var result = await new DirectHarness().DeliverAsync(peer.Port);

        Assert.Equal((state, code, enhanced), Reply(result));
        Assert.Equal(throttled, result.Throttled);
        Assert.Empty(peer.Messages);
    }

    [Fact]
    public async Task A_refused_sender_is_not_reported_as_a_missing_recipient_mailbox()
    {
        await using var peer = new FakeSmtpPeer();
        peer.Replies["MAIL"] = "550 5.1.1 Sender unknown";

        var result = await new DirectHarness().DeliverAsync(peer.Port);

        Assert.Equal((RecipientState.Rejected, 550, (string?)null), Reply(result));
    }

    [Theory]
    [InlineData("451 4.3.0 Later", RecipientState.Deferred)]
    [InlineData("552 5.2.2 Mailbox full", RecipientState.Rejected)]
    public async Task The_final_reply_decides_after_the_data(string reply, RecipientState state)
    {
        await using var peer = new FakeSmtpPeer();
        peer.Replies["END"] = reply;

        var result = await new DirectHarness().DeliverAsync(peer.Port);

        Assert.Equal(state, Only(result).State);
        Assert.Single(peer.Messages);
    }

    [Fact]
    public async Task A_message_larger_than_the_host_takes_is_refused_without_offering_it()
    {
        await using var peer = new FakeSmtpPeer { Size = 200 };
        var harness = new DirectHarness();
        var result = await harness.DeliverAsync(peer.Port);

        Assert.Equal((RecipientState.Rejected, 552, "5.3.4"), Reply(result));
        Assert.Equal("message_too_large", result.Reason);
        Assert.Equal(0, harness.Fences);
    }

    [Fact]
    public async Task Nothing_is_offered_when_the_fence_refuses()
    {
        await using var peer = new FakeSmtpPeer();
        var harness = new DirectHarness { RefuseFence = true };
        var result = await harness.DeliverAsync(peer.Port);

        Assert.False(result.HandedOff);
        Assert.Equal("not_started", result.Reason);
        Assert.DoesNotContain(peer.Commands, x => x.StartsWith("MAIL", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_session_comes_from_the_reserved_address()
    {
        await using var peer = new FakeSmtpPeer();
        var harness = new DirectHarness { LocalAddress = IPAddress.Parse("127.0.0.3") };
        Assert.Equal(RecipientState.Accepted, Only(await harness.DeliverAsync(peer.Port)).State);
        Assert.Equal(harness.LocalAddress, peer.Clients[0].Address);
    }

    [Fact]
    public async Task A_domain_without_mx_records_is_its_own_mail_host()
    {
        await using var peer = new FakeSmtpPeer();
        var harness = new DirectHarness();
        harness.Dns.Remove("example.org", DnsRecordType.Mx);
        harness.Dns.A("example.org", "127.0.0.1");

        Assert.Equal(RecipientState.Accepted, Only(await harness.DeliverAsync(peer.Port)).State);
    }

    [Theory]
    [InlineData("null", RecipientState.Rejected, 556, "5.1.10", "null_mx")]
    [InlineData("nxdomain", RecipientState.Rejected, 550, "5.1.2", "no_such_domain")]
    [InlineData("no-address", RecipientState.Rejected, 550, "5.4.4", "no_public_address")]
    [InlineData("mx-unavailable", RecipientState.Deferred, null, null, "dns_failed")]
    [InlineData("address-unavailable", RecipientState.Deferred, null, null, "dns_failed")]
    [InlineData("other-family", RecipientState.Deferred, null, null, "address_family")]
    public async Task Without_a_host_to_connect_to_the_dns_answer_decides(string dns, RecipientState state, int? code,
        string? enhanced, string reason)
    {
        var harness = new DirectHarness();
        harness.Dns.Remove("example.org", DnsRecordType.Mx);
        harness.Dns.Remove("localhost", DnsRecordType.A);
        switch (dns)
        {
            case "null": harness.Dns.Mx("example.org", 0, "."); break;
            case "nxdomain": break;
            case "no-address": harness.Dns.Mx("example.org", 10, "mx1.example.org"); break;
            case "mx-unavailable": harness.Dns.Unavailable.Add(("example.org", DnsRecordType.Mx)); break;
            case "address-unavailable":
                harness.Dns.Mx("example.org", 10, "mx1.example.org");
                harness.Dns.Unavailable.Add(("mx1.example.org", DnsRecordType.A));
                break;
            default:
                harness.Dns.Mx("example.org", 10, "mx1.example.org").Aaaa("mx1.example.org", "2a00:1450::1");
                break;
        }

        var result = await harness.DeliverAsync(25, lab: false);

        Assert.Equal((state, code, enhanced), Reply(result));
        Assert.Equal(reason, result.Reason);
        Assert.False(result.HandedOff);
        Assert.Empty(harness.Connected);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.0.0.5")]
    [InlineData("169.254.169.254")]
    [InlineData("192.168.1.10")]
    [InlineData("198.51.100.7")]
    [InlineData("93.184.216.34")]
    public async Task A_host_that_resolves_to_a_private_or_own_address_is_never_connected(string address)
    {
        var harness = new DirectHarness();
        harness.Dns.Remove("localhost", DnsRecordType.A);
        harness.Dns.A("localhost", address);

        // The last address is public, and the delivery host's own.
        var result = await harness.DeliverAsync(25, lab: false, own: [IPAddress.Parse("93.184.216.34")]);

        Assert.Equal((RecipientState.Rejected, "no_public_address"), (Only(result).State, result.Reason));
        Assert.Empty(harness.Connected);
    }

    [Fact]
    public async Task Only_the_public_addresses_of_a_host_are_tried()
    {
        var harness = new DirectHarness();
        harness.Dns.A("localhost", "93.184.215.14");

        var result = await harness.DeliverAsync(25, lab: false);

        Assert.Equal((RecipientState.Deferred, "connect_failed"), (Only(result).State, result.Reason));
        Assert.Equal(["93.184.215.14:25"], harness.Connected.Select(x => x.ToString()));
    }

    [Fact]
    public async Task A_direct_unit_is_never_handed_to_a_relay()
    {
        await using var peer = new FakeSmtpPeer();
        var relay = new MailKitEmailTransport(new SmtpRelayOptions("localhost", peer.Port, SmtpRelayTls.StartTls,
            "relay-user", "synthetic-password"), null, peer.Trust);
        var harness = new DirectHarness();

        var result = await relay.DeliverAsync(new(SyntheticMail.Create(harness.To), null, [harness.To], harness.Route),
            _ => Task.FromResult<HandoffGrant?>(new(harness.Token, [harness.To])), CancellationToken.None);

        Assert.Equal((false, "not_configured"), (result.HandedOff, result.Reason));
        Assert.Equal(0, peer.Connections);
    }
}
