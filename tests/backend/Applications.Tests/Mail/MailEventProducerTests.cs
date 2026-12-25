using System.Net;
using System.Net.Sockets;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Which event each change of a message records (003 plan, producer mapping; 003-AC-03).</summary>
[Collection("DKIM signing")]
public sealed class MailEventProducerTests : PostgresHostFixture
{
    private const string First = "first@example.org", Second = "second@example.net", Third = "third@example.com";
    private const string Accepted = "email.accepted:-:-:-:-:-:1";
    private static CancellationToken Ct => CancellationToken.None;

    private Task<DeliveryLab> LabAsync() => DeliveryLab.CreateAsync(ScopedConnection, schema);

    /// <summary>Events in order, as "type:recipient:attempt:code:enhanced:reason:transport".</summary>
    private static async Task<string[]> EventsAsync(DeliveryLab lab, Guid message) => (await lab.ScalarAsync<string>($"""
        SELECT string_agg(concat_ws(':',type,coalesce(recipient_index::text,'-'),coalesce(attempt::text,'-'),
            coalesce(smtp_code::text,'-'),coalesce(enhanced_status,'-'),coalesce(reason,'-'),coalesce(transport::text,'-')),
            '|' ORDER BY sequence) FROM email_events WHERE message_id='{message}'
        """))?.Split('|') ?? [];

    private static DeliveryService Unreachable(DeliveryLab lab)
    {
        using var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        return lab.Service(new MailKitEmailTransport(new SmtpRelayOptions("127.0.0.1", port, SmtpRelayTls.StartTls)));
    }

    [Fact]
    public async Task Acceptance_is_recorded_once()
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("once", First);
        await lab.SubmitAsync("once", First);
        await lab.SubmitAsync("once", Second);

        Assert.Equal([Accepted], await EventsAsync(lab, message));
        Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM email_events"));
    }

    [Fact]
    public async Task Each_relay_outcome_is_recorded_for_its_recipient()
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("outcomes", First, Second, Third);
        await using var peer = new FakeSmtpPeer();
        peer.Replies["RCPT:" + Second] = "550 5.1.1 No such user";
        peer.Replies["RCPT:" + Third] = "450 4.7.1 Greylisted";
        var service = lab.Deployment(peer);
        await service.RunOnceAsync(Ct);
        await lab.MakeDueAsync();
        await service.RunOnceAsync(Ct);
        peer.Replies.Clear();
        await lab.MakeDueAsync();
        await service.RunOnceAsync(Ct);

        Assert.Equal([Accepted, "email.relayed:0:1:250:2.0.0:-:1", "email.bounced:1:1:550:5.1.1:mailbox_unknown:1",
            "email.deferred:2:1:450:4.7.1:throttled:1", "email.deferred:2:2:450:4.7.1:throttled:1",
            "email.relayed:2:3:250:2.0.0:-:1"], await EventsAsync(lab, message));
    }

    [Fact]
    public async Task A_relay_that_cannot_be_reached_defers_and_an_elapsed_window_fails()
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("expiry", First);
        var service = Unreachable(lab);
        await service.RunOnceAsync(Ct);
        await lab.ExecuteAsync("UPDATE email_outbox_deliveries SET expires_at=clock_timestamp()-interval '1 second'");
        await service.RunOnceAsync(Ct);

        Assert.Equal([Accepted, "email.deferred:0:1:-:-:connection_failed:1", "email.failed:0:1:-:-:expired:1"],
            await EventsAsync(lab, message));
    }

    [Fact]
    public async Task An_interrupted_handoff_is_uncertain_and_neither_delivered_nor_failed()
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("uncertain", First);
        await lab.ExecuteAsync("UPDATE email_outbox_deliveries SET state='handing_off', attempts=1, "
            + "lease_id=gen_random_uuid(), lease_until=clock_timestamp()-interval '1 second'");
        await using var peer = new FakeSmtpPeer();
        await lab.Deployment(peer).RunOnceAsync(Ct);

        Assert.Equal([Accepted, "email.uncertain:0:1:-:-:handoff_unknown:1"], await EventsAsync(lab, message));
    }

    [Theory]
    [InlineData("revoked", "authorization_denied")]
    [InlineData("suppressed", "recipient_suppressed")]
    public async Task A_refusal_before_the_handoff_fails_every_recipient(string change, string reason)
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("refused", First, Second);
        if (change == "revoked") await lab.Keys.RevokeAsync(lab.Actor, lab.ApiKey, Ct);
        else await lab.ExecuteAsync($"INSERT INTO email_recipient_suppressions(tenant_id,address,actor_id) VALUES ('{lab.TenantId}','{Second}','{lab.AdminId}')");
        await using var peer = new FakeSmtpPeer();
        await lab.Deployment(peer).RunOnceAsync(Ct);

        Assert.Equal([Accepted, $"email.failed:0:1:-:-:{reason}:1", $"email.failed:1:1:-:-:{reason}:1"],
            await EventsAsync(lab, message));
    }

    [Theory]
    [InlineData("SELECT rystem_api_key_bounce_record('{0}','{1}','{2}',{3})")]
    public async Task A_report_after_acceptance_is_recorded_once_as_deferred_or_bounced(string record)
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("report", First);
        await using var peer = new FakeSmtpPeer();
        await lab.Deployment(peer).RunOnceAsync(Ct);
        string Report(int kind) => string.Format(record, lab.TenantId, message, First, kind);

        foreach (var kind in new[] { 1, 1, 2, 2 }) await lab.ExecuteAsync(Report(kind));

        // A hard report through the private channel suppresses, which is what an unknown mailbox does.
        Assert.Equal([Accepted, "email.relayed:0:1:250:2.0.0:-:1", "email.deferred:0:1:-:-:temporary:1",
            "email.bounced:0:1:-:-:mailbox_unknown:1"], await EventsAsync(lab, message));
    }

    [Fact]
    public async Task Direct_acceptance_is_delivered()
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("direct", First);
        await lab.ExecuteAsync("UPDATE email_outbox_deliveries SET kind=3");

        await lab.ExecuteAsync("UPDATE email_outbox_recipients SET state='accepted', reply_code=250, enhanced_status='2.0.0'");

        Assert.Equal("email.delivered:0:-:250:2.0.0:-:3", (await EventsAsync(lab, message))[1]);
    }
}
