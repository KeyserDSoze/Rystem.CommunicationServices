using System.Text;
using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>A test message from the portal goes through the same acceptance and delivery path as API mail (002-AC-28).</summary>
[Collection("DKIM signing")]
public sealed class PortalTestSendTests : PostgresHostFixture
{
    private const string Recipient = "owner@example.org";
    private static CancellationToken Ct => CancellationToken.None;

    private Task<DeliveryLab> LabAsync(TransportKind? selected = TransportKind.PlatformRelay) =>
        DeliveryLab.CreateAsync(ScopedConnection, schema, selected);

    private static PortalTestSendService Service(DeliveryLab lab) =>
        new(new PostgresMessageQueryStore(lab.Database), new DomainAdmissionPolicy(allowTestDomains: true), TimeProvider.System);

    private static async Task<Guid> SendAsync(DeliveryLab lab, string recipient = Recipient)
    {
        var result = await Service(lab).SendAsync(lab.Actor, lab.SenderId, recipient, Ct);
        Assert.Equal(TestSendStatus.Enqueued, result.Status);
        return result.MessageId!.Value;
    }

    [Fact]
    public async Task A_test_message_is_signed_delivered_like_api_mail_marked_and_audited()
    {
        await using var lab = await LabAsync();
        var message = await SendAsync(lab);
        Assert.Equal("portal_test:true", await lab.ScalarAsync<string>(
            $"SELECT origin||':'||(key_id IS NULL)::text FROM email_outbox WHERE id='{message}'"));
        Assert.Equal(("pending", null, 0), await lab.MessageAsync(message));
        var audit = await lab.ScalarAsync<string>(
            "SELECT string_agg(a::text,'|') FROM email_transport_audit a WHERE action='message.test_sent'");
        Assert.Contains(message.ToString(), audit);
        Assert.Contains(lab.AdminId.ToString(), audit);
        Assert.DoesNotContain("example.org", audit);

        await using var peer = new FakeSmtpPeer();
        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await lab.Deployment(peer).RunOnceAsync(Ct));
        Assert.Equal(("sent", null, 1), await lab.MessageAsync(message));
        Assert.Equal(new[] { "accepted:250:2.0.0" }, await lab.RecipientsAsync(message));
        var mime = Encoding.UTF8.GetString(Assert.Single(peer.Messages));
        Assert.Contains("DKIM-Signature:", mime);
        Assert.Contains("From: sender@mail.test", mime);
        Assert.Contains("To: " + Recipient, mime);
        Assert.Contains("Test message", mime);
    }

    [Fact]
    public async Task A_test_message_is_never_billed_and_needs_an_active_subscription()
    {
        await using var lab = await LabAsync();
        await lab.ExecuteAsync($"INSERT INTO marketplace_subscriptions(subscription_id,tenant_id,state) VALUES ('sub-1','{lab.TenantId}','active')");
        await SendAsync(lab);
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM marketplace_usage"));

        await lab.ExecuteAsync("UPDATE marketplace_subscriptions SET state='suspended'");
        var refused = await Service(lab).SendAsync(lab.Actor, lab.SenderId, Recipient, Ct);

        Assert.Equal(TestSendStatus.SubscriptionInactive, refused.Status);
        Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM email_outbox"));
    }

    [Fact]
    public async Task A_refused_test_stores_nothing_and_says_why()
    {
        await using var lab = await LabAsync();
        var service = Service(lab);
        async Task<TestSendStatus> Try(MembershipActor? actor = null, Guid? sender = null, string recipient = Recipient) =>
            (await service.SendAsync(actor ?? lab.Actor, sender ?? lab.SenderId, recipient, Ct)).Status;

        foreach (var invalid in new[] { "", "not-an-address", "a@example.org, b@example.org", "owner@example.org\r\nBcc: x@example.org" })
            Assert.Equal(TestSendStatus.RecipientInvalid, await Try(recipient: invalid));
        Assert.Equal(TestSendStatus.SenderNotReady, await Try(sender: Guid.NewGuid()));
        Assert.Equal(TestSendStatus.Forbidden, await Try(lab.Actor with { Version = 1 }));
        Assert.Equal(TestSendStatus.Forbidden, await Try(lab.Actor with { AdministratorId = Guid.NewGuid() }));

        await lab.ExecuteAsync("UPDATE email_senders SET enabled=false");
        Assert.Equal(TestSendStatus.SenderNotReady, await Try());
        await lab.ExecuteAsync("UPDATE email_senders SET enabled=true");
        await lab.ExecuteAsync("UPDATE email_domains SET verified_until=clock_timestamp()-interval '1 minute'");
        Assert.Equal(TestSendStatus.SenderNotReady, await Try());
        await lab.ExecuteAsync("UPDATE email_domains SET verified_until=clock_timestamp()+interval '1 hour'");

        await lab.ExecuteAsync($"INSERT INTO email_recipient_suppressions(tenant_id,address,actor_id) VALUES ('{lab.TenantId}','{Recipient}','{lab.AdminId}')");
        Assert.Equal(TestSendStatus.RecipientSuppressed, await Try(recipient: "Owner@Example.org"));
        await lab.ExecuteAsync("DELETE FROM email_recipient_suppressions");
        await lab.ExecuteAsync($"INSERT INTO email_bounce_holds(tenant_id) VALUES ('{lab.TenantId}')");
        Assert.Equal(TestSendStatus.SendingOnHold, await Try());
        await lab.ExecuteAsync("DELETE FROM email_bounce_holds");
        await lab.ExecuteAsync("DELETE FROM email_transport_configurations");
        Assert.Equal(TestSendStatus.TransportNotConfigured, await Try());
        await lab.SelectAsync(TransportKind.PlatformRelay);

        // The test counts against the organization's sending budget.
        await lab.ExecuteAsync($"""
            INSERT INTO email_send_tenant_budget(tenant_id,started_at,attempts) VALUES ('{lab.TenantId}',clock_timestamp(),200)
            ON CONFLICT (tenant_id) DO UPDATE SET started_at=clock_timestamp(),attempts=200
            """);
        Assert.Equal(TestSendStatus.Throttled, await Try());
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM email_outbox"));
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM email_transport_audit"));
    }

    [Fact]
    public async Task An_organization_sends_at_most_ten_tests_an_hour()
    {
        await using var lab = await LabAsync();
        for (var i = 0; i < 10; i++) await SendAsync(lab);
        var refused = await Service(lab).SendAsync(lab.Actor, lab.SenderId, Recipient, Ct);
        Assert.Equal(TestSendStatus.LimitReached, refused.Status);
        Assert.InRange(refused.RetryAfter!.Value, TimeSpan.FromMinutes(59), TimeSpan.FromMinutes(60));
        // The limit is about tests only.
        await lab.EnqueueAsync("api-after-tests", Recipient);
        await lab.ExecuteAsync("UPDATE email_outbox SET created_at=created_at-interval '1 hour' WHERE origin='portal_test'");
        await SendAsync(lab);
    }

    [Fact]
    public async Task A_sender_disabled_after_acceptance_stops_the_test_before_anything_leaves()
    {
        await using var lab = await LabAsync();
        var message = await SendAsync(lab);
        await lab.ExecuteAsync("UPDATE email_senders SET enabled=false, version=version+1");
        await using var peer = new FakeSmtpPeer();
        await lab.Deployment(peer).RunOnceAsync(Ct);
        Assert.Equal(("failed", "authorization_denied", 1), await lab.MessageAsync(message));
        Assert.Empty(peer.Messages);
    }

    [Fact]
    public async Task The_tenant_role_needs_only_the_three_message_functions()
    {
        await using var lab = await LabAsync();
        var connection = await lab.RoleAsync("rystem_admin_message_list(uuid,uuid,bigint,uuid,text,uuid,timestamptz,timestamptz,uuid,integer,uuid), "
            + "rystem_admin_test_sender(uuid,uuid,bigint,uuid), rystem_admin_outbox_test_enqueue(uuid,uuid,bigint,uuid,text,text,bytea,text,text,text), rystem_admin_outbox_test_replay(uuid,uuid,bigint,text,bytea), rystem_admin_content_refused(uuid,uuid,bigint), rystem_admin_content_precheck(uuid,uuid,bigint,uuid,integer)");
        await using var restricted = TenantDatabase.FromDedicatedSource(NpgsqlDataSource.Create(connection));
        var store = new PostgresMessageQueryStore(restricted);
        var result = await new PortalTestSendService(store, new DomainAdmissionPolicy(allowTestDomains: true), TimeProvider.System)
            .SendAsync(lab.Actor, lab.SenderId, Recipient, Ct);
        Assert.Equal(TestSendStatus.Enqueued, result.Status);
        var listed = Assert.Single((await store.ListAsync(lab.Actor, new(null, null, null, null, null, 25), Ct)).Items);
        Assert.Equal((result.MessageId!.Value, "portal_test"), (listed.Id, listed.Origin));
        await using var direct = NpgsqlDataSource.Create(connection);
        await using var command = direct.CreateCommand("SELECT count(*) FROM email_outbox");
        Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteScalarAsync())).SqlState);
    }

    [Fact]
    public async Task An_api_key_cannot_read_a_portal_test()
    {
        await using var lab = await LabAsync();
        var message = await SendAsync(lab);
        Assert.Equal(0L, await lab.ScalarAsync<long>(
            $"SELECT count(*) FROM rystem_api_key_outbox_status('{lab.TenantId}','{lab.ApiKey}','{message}')"));
    }
}
