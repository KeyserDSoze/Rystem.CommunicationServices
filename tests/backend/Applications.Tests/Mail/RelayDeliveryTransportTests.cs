using System.Net;
using System.Net.Sockets;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>002-FR-012/013: every phase of a session against a scripted relay. Only a failure after the message
/// data started, without a parsed final reply, is uncertain.</summary>
[Collection("DKIM signing")]
public sealed class RelayDeliveryTransportTests
{
    private const string First = "first@example.org", Second = "second@example.net", Third = "third@example.com";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Accepted_message_reports_every_recipient(bool implicitTls)
    {
        await using var peer = new FakeSmtpPeer(implicitTls);
        var run = await RunAsync(peer, SyntheticMail.Create(First, Second));

        Assert.True(run.Result.HandedOff);
        Assert.Equal(1, run.Begins);
        Assert.All(run.Result.Recipients, x => Assert.Equal((RecipientState.Accepted, 250, "2.0.0"),
            (x.State, x.Code!.Value, x.EnhancedStatus)));
        Assert.Equal(new[] { First, Second }, run.Result.Recipients.Select(x => x.Address));
        Assert.Single(peer.Messages);
        Assert.Contains(peer.Commands, x => x.StartsWith("MAIL FROM:<sender@mail.test>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Unreachable_relay_is_deferred_without_reaching_the_fence()
    {
        using var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();

        var run = await RunAsync(Endpoint("127.0.0.1", port), SyntheticMail.Create(First));

        AssertDeferredBeforeFence(run, "connect_failed");
    }

    [Theory]
    [InlineData("missing.example.com", "dns_failed")]
    [InlineData("rebound.example.com", "address_not_allowed")]
    [InlineData("127.0.0.1", "address_not_allowed")]
    public async Task Portal_relay_destination_is_checked_before_connecting(string host, string reason)
    {
        var run = await RunAsync(Endpoint(host, 587, allowPrivate: false), SyntheticMail.Create(First));

        AssertDeferredBeforeFence(run, reason);
    }

    [Theory]
    [InlineData(PeerDrop.Greeting)]
    [InlineData(PeerDrop.Ehlo)]
    [InlineData(PeerDrop.StartTls)]
    [InlineData(PeerDrop.Auth)]
    public async Task Disconnect_during_session_setup_is_deferred(PeerDrop drop)
    {
        await using var peer = new FakeSmtpPeer { Drop = drop };

        var run = await RunAsync(peer, SyntheticMail.Create(First));

        Assert.Equal(0, run.Begins);
        Assert.False(run.Result.HandedOff);
        Assert.Equal(RecipientState.Deferred, Assert.Single(run.Result.Recipients).State);
        Assert.DoesNotContain(peer.Commands, x => x.StartsWith("MAIL", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("AUTH", "535 5.7.8 Bad credentials", "auth_failed")]
    [InlineData("AUTH", "454 4.7.0 Temporary", "auth_failed")]
    [InlineData("GREETING", "554 5.7.1 Go away", "relay_reply")]
    [InlineData("GREETING", "421 4.3.2 Busy", "relay_reply")]
    public async Task Negative_reply_during_setup_is_deferred_even_when_permanent(string command, string reply, string reason)
    {
        await using var peer = new FakeSmtpPeer();
        peer.Replies[command] = reply;

        var run = await RunAsync(peer, SyntheticMail.Create(First));

        AssertDeferredBeforeFence(run, reason);
    }

    [Fact]
    public async Task Missing_starttls_and_untrusted_certificate_are_deferred_without_credentials()
    {
        await using var plain = new FakeSmtpPeer { OfferStartTls = false };
        AssertDeferredBeforeFence(await RunAsync(plain, SyntheticMail.Create(First)), "tls_failed");
        Assert.DoesNotContain(plain.Commands, x => x.StartsWith("AUTH", StringComparison.Ordinal));

        await using var untrusted = new FakeSmtpPeer();
        var run = await RunAsync(Endpoint("localhost", untrusted.Port), SyntheticMail.Create(First), trust: null);
        AssertDeferredBeforeFence(run, "tls_failed");
        Assert.DoesNotContain(untrusted.Commands, x => x.StartsWith("AUTH", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(PeerDrop.Mail, RecipientState.Deferred)]
    [InlineData(PeerDrop.Rcpt, RecipientState.Deferred)]
    [InlineData(PeerDrop.Data, RecipientState.Deferred)]
    [InlineData(PeerDrop.DuringData, RecipientState.Uncertain)]
    [InlineData(PeerDrop.FinalReply, RecipientState.Uncertain)]
    [InlineData(PeerDrop.AfterFinalReply, RecipientState.Accepted)]
    public async Task Disconnect_after_the_fence_is_uncertain_only_once_data_started(PeerDrop drop, RecipientState expected)
    {
        await using var peer = new FakeSmtpPeer { Drop = drop };

        var run = await RunAsync(peer, SyntheticMail.Create(First, Second));

        Assert.True(run.Result.HandedOff);
        Assert.All(run.Result.Recipients, x => Assert.Equal(expected, x.State));
        Assert.Equal(2, run.Result.Recipients.Count);
    }

    [Theory]
    [InlineData("MAIL", "451 4.3.0 Later", RecipientState.Deferred, 451, "4.3.0")]
    [InlineData("MAIL", "550 5.7.1 Sender refused", RecipientState.Rejected, 550, "5.7.1")]
    [InlineData("DATA", "451 4.3.0 Later", RecipientState.Deferred, 451, "4.3.0")]
    [InlineData("DATA", "554 5.6.0 Refused", RecipientState.Rejected, 554, "5.6.0")]
    [InlineData("END", "452 4.3.1 Full", RecipientState.Deferred, 452, "4.3.1")]
    [InlineData("END", "554 5.6.0 Content refused", RecipientState.Rejected, 554, "5.6.0")]
    public async Task Negative_reply_to_the_message_is_definitive(string command, string reply, RecipientState expected,
        int code, string enhanced)
    {
        await using var peer = new FakeSmtpPeer();
        peer.Replies[command] = reply;

        var run = await RunAsync(peer, SyntheticMail.Create(First, Second));

        Assert.True(run.Result.HandedOff);
        Assert.All(run.Result.Recipients, x => Assert.Equal((expected, code, enhanced), (x.State, x.Code!.Value, x.EnhancedStatus)));
        Assert.Equal(2, run.Result.Recipients.Count);
    }

    // A code about a mailbox in the answer to MAIL is about our sender: it must neither suppress the recipients nor
    // count against the organization (015-AC-10).
    [Theory]
    [InlineData("550 5.1.1 Sender unknown", 550)]
    [InlineData("553 5.1.3 Bad sender address", 553)]
    [InlineData("550 5.2.1 Account disabled", 550)]
    public async Task A_refused_sender_is_not_reported_as_a_missing_recipient_mailbox(string reply, int code)
    {
        await using var peer = new FakeSmtpPeer();
        peer.Replies["MAIL"] = reply;

        var run = await RunAsync(peer, SyntheticMail.Create(First, Second));

        Assert.All(run.Result.Recipients, x => Assert.Equal((RecipientState.Rejected, code, (string?)null),
            (x.State, x.Code!.Value, x.EnhancedStatus)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Each_recipient_keeps_its_own_outcome(bool pipelining)
    {
        await using var peer = new FakeSmtpPeer { OfferPipelining = pipelining };
        peer.Replies["RCPT:" + Second] = "550 5.1.1 No such user";
        peer.Replies["RCPT:" + Third] = "450 4.2.1 Greylisted";

        var run = await RunAsync(peer, SyntheticMail.Create(First, Second, Third));

        var outcomes = run.Result.Recipients.ToDictionary(x => x.Address, x => (x.State, x.Code, x.EnhancedStatus));
        Assert.Equal((RecipientState.Accepted, 250, "2.0.0"), outcomes[First]);
        Assert.Equal((RecipientState.Rejected, 550, "5.1.1"), outcomes[Second]);
        Assert.Equal((RecipientState.Deferred, 450, "4.2.1"), outcomes[Third]);
        Assert.Single(peer.Messages);
    }

    [Fact]
    public async Task No_data_is_sent_when_every_recipient_is_refused()
    {
        await using var peer = new FakeSmtpPeer();
        peer.Replies["RCPT"] = "550 5.1.1 No such user";

        var run = await RunAsync(peer, SyntheticMail.Create(First, Second));

        Assert.All(run.Result.Recipients, x => Assert.Equal(RecipientState.Rejected, x.State));
        Assert.DoesNotContain(peer.Commands, x => x == "DATA");
        Assert.Empty(peer.Messages);
    }

    [Fact]
    public async Task Only_the_granted_recipients_are_offered_while_headers_keep_all()
    {
        await using var peer = new FakeSmtpPeer();
        var email = SyntheticMail.Create(First, Second);

        var run = await RunAsync(peer, email, pending: [Second]);

        Assert.Equal(Second, Assert.Single(run.Result.Recipients).Address);
        Assert.Equal("RCPT TO:<" + Second + ">", Assert.Single(peer.Commands, x => x.StartsWith("RCPT", StringComparison.Ordinal)));
        Assert.Equal(email.CopyMime(), Assert.Single(peer.Messages));
    }

    [Fact]
    public async Task Refused_fence_sends_nothing()
    {
        await using var peer = new FakeSmtpPeer();
        var email = SyntheticMail.Create(First);
        var transport = new MailKitEmailTransport(null, new SafeSocketConnector(new FakeHostResolver()), peer.Trust);

        var result = await transport.DeliverAsync(new(email, Endpoint("localhost", peer.Port), [First]),
            _ => Task.FromResult<HandoffGrant?>(null), CancellationToken.None);

        Assert.False(result.HandedOff);
        Assert.Empty(result.Recipients);
        Assert.DoesNotContain(peer.Commands, x => x.StartsWith("MAIL", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Failure_of_the_fence_itself_is_passed_to_the_caller()
    {
        await using var peer = new FakeSmtpPeer();
        var transport = new MailKitEmailTransport(null, new SafeSocketConnector(new FakeHostResolver()), peer.Trust);

        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.DeliverAsync(
            new(SyntheticMail.Create(First), Endpoint("localhost", peer.Port), [First]),
            _ => throw new InvalidOperationException("fence"), CancellationToken.None));

        Assert.DoesNotContain(peer.Commands, x => x.StartsWith("MAIL", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cancellation_between_fence_and_data_is_deferred()
    {
        await using var peer = new FakeSmtpPeer();
        using var cancellation = new CancellationTokenSource();
        var transport = new MailKitEmailTransport(null, new SafeSocketConnector(new FakeHostResolver()), peer.Trust);

        var result = await transport.DeliverAsync(new(SyntheticMail.Create(First), Endpoint("localhost", peer.Port), [First]),
            _ =>
            {
                cancellation.Cancel();
                return Task.FromResult<HandoffGrant?>(new(Guid.NewGuid(), [First]));
            }, cancellation.Token);

        Assert.True(result.HandedOff);
        Assert.Equal(RecipientState.Deferred, Assert.Single(result.Recipients).State);
        Assert.Empty(peer.Messages);
    }

    [Fact]
    public async Task Deployment_relay_keeps_its_private_return_path_and_envelope_identifier()
    {
        await using var peer = new FakeSmtpPeer { OfferDsn = true };
        var options = new SmtpRelayOptions("localhost", peer.Port, SmtpRelayTls.StartTls, "relay-user", "synthetic-password",
            "feedback@lab.test");
        var transport = new MailKitEmailTransport(options, new SafeSocketConnector(new FakeHostResolver()), peer.Trust);
        var token = Guid.NewGuid();

        var result = await transport.DeliverAsync(new(SyntheticMail.Create(First), null, [First]),
            _ => Task.FromResult<HandoffGrant?>(new(token, [First])), CancellationToken.None);

        Assert.Equal(RecipientState.Accepted, Assert.Single(result.Recipients).State);
        Assert.Contains(peer.Commands, x => x.StartsWith("MAIL FROM:<feedback@lab.test>", StringComparison.Ordinal)
            && x.Contains("ENVID=" + token.ToString("N"), StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deployment_return_path_without_a_private_envelope_identifier_sends_nothing(bool messageId)
    {
        await using var peer = new FakeSmtpPeer { OfferDsn = true };
        var options = new SmtpRelayOptions("localhost", peer.Port, SmtpRelayTls.StartTls, dsnReturnPath: "feedback@lab.test");
        var transport = new MailKitEmailTransport(options, new SafeSocketConnector(new FakeHostResolver()), peer.Trust);
        var email = SyntheticMail.Create(First);

        var result = await transport.DeliverAsync(new(email, null, [First]),
            _ => Task.FromResult<HandoffGrant?>(new(messageId ? email.Envelope.MessageId : Guid.Empty, [First])),
            CancellationToken.None);

        Assert.Equal(("invalid_correlation", RecipientState.Deferred), (result.Reason, Assert.Single(result.Recipients).State));
        Assert.DoesNotContain(peer.Commands, x => x.StartsWith("MAIL", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Platform_unit_without_any_relay_is_deferred()
    {
        var transport = new MailKitEmailTransport(null, new SafeSocketConnector(new FakeHostResolver()));

        var result = await transport.DeliverAsync(new(SyntheticMail.Create(First), null, [First]),
            _ => throw new InvalidOperationException("The fence must not be reached."), CancellationToken.None);

        Assert.Equal((false, "not_configured", RecipientState.Deferred),
            (result.HandedOff, result.Reason, Assert.Single(result.Recipients).State));
    }

    private static RelayEndpoint Endpoint(string host, int port, bool allowPrivate = true) =>
        new(host, port, RelayTlsMode.StartTls, "relay-user", "synthetic-password", allowPrivate);

    private static void AssertDeferredBeforeFence((DeliveryResult Result, int Begins) run, string reason)
    {
        Assert.Equal(0, run.Begins);
        Assert.False(run.Result.HandedOff);
        Assert.Equal(reason, run.Result.Reason);
        Assert.All(run.Result.Recipients, x => Assert.Equal(RecipientState.Deferred, x.State));
        Assert.NotEmpty(run.Result.Recipients);
    }

    private static Task<(DeliveryResult Result, int Begins)> RunAsync(FakeSmtpPeer peer, OutboundEmail email,
        string[]? pending = null) =>
        RunAsync(new RelayEndpoint("localhost", peer.Port, peer.ImplicitTls ? RelayTlsMode.ImplicitTls : RelayTlsMode.StartTls,
            "relay-user", "synthetic-password", true), email, peer.Trust, pending);

    private static Task<(DeliveryResult Result, int Begins)> RunAsync(RelayEndpoint relay, OutboundEmail email,
        string[]? pending = null) => RunAsync(relay, email, null, pending);

    private static async Task<(DeliveryResult Result, int Begins)> RunAsync(RelayEndpoint relay, OutboundEmail email,
        SmtpAdditionalTrust? trust, string[]? pending = null)
    {
        var resolver = new FakeHostResolver();
        var transport = new MailKitEmailTransport(null, new SafeSocketConnector(resolver), trust);
        var begins = 0;
        var recipients = pending ?? email.Envelope.Recipients.ToArray();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var result = await transport.DeliverAsync(new(email, relay, recipients), _ =>
        {
            begins++;
            return Task.FromResult<HandoffGrant?>(new(Guid.NewGuid(), recipients));
        }, timeout.Token);
        return (result, begins);
    }
}
