using System.Net;
using System.Net.Sockets;
using System.Text;
using Npgsql;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Delivery units through the restricted functions, from acceptance to the final state (002-US-02).</summary>
[Collection("DKIM signing")]
public sealed class DeliveryStoreTests : PostgresHostFixture
{
    private const string First = "first@example.org", Second = "second@example.net", Third = "third@example.com";
    private static readonly TransportKind[] Kinds = [TransportKind.PlatformRelay, TransportKind.TenantRelay];
    private static CancellationToken Ct => CancellationToken.None;

    private Task<DeliveryLab> LabAsync(TransportKind? selected = TransportKind.PlatformRelay) =>
        DeliveryLab.CreateAsync(ScopedConnection, schema, selected);

    [Fact]
    public async Task Unreachable_relay_is_retried_on_the_schedule_and_delivers_once_it_is_back()
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("outage", First);
        using var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        var unreachable = lab.Service(new MailKitEmailTransport(new SmtpRelayOptions("127.0.0.1", port, SmtpRelayTls.StartTls)));

        Assert.Equal(DispatchCycleResult.RetryRecorded, await unreachable.RunOnceAsync(Ct));
        Assert.Equal(("pending", null, 1), await lab.MessageAsync(message));
        Assert.Equal(("pending", 1, "connect_failed"), await lab.UnitAsync(message));
        Assert.True(await lab.ScalarAsync<bool>("SELECT next_attempt_at BETWEEN clock_timestamp()+interval '50 seconds' "
            + "AND clock_timestamp()+interval '61 seconds' AND return_path_token IS NULL FROM email_outbox_deliveries"));
        Assert.Equal(DispatchCycleResult.Idle, await unreachable.RunOnceAsync(Ct));

        // Far beyond the old limit of five attempts, and still waiting.
        for (var attempt = 2; attempt <= 7; attempt++)
        {
            await lab.MakeDueAsync();
            Assert.Equal(DispatchCycleResult.RetryRecorded, await unreachable.RunOnceAsync(Ct));
        }
        Assert.Equal(("pending", null, 7), await lab.MessageAsync(message));
        Assert.True(await lab.ScalarAsync<bool>("SELECT next_attempt_at > clock_timestamp()+interval '3 hours' FROM email_outbox_deliveries"));

        await using var peer = new FakeSmtpPeer();
        await lab.MakeDueAsync();
        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await lab.Deployment(peer).RunOnceAsync(Ct));
        Assert.Equal(("sent", null, 8), await lab.MessageAsync(message));
        Assert.Equal(new[] { "accepted:250:2.0.0" }, await lab.RecipientsAsync(message));
        Assert.Single(peer.Messages);
    }

    [Fact]
    public async Task Each_recipient_is_retried_or_finished_on_its_own()
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("partial", First, Second, Third);
        await using var peer = new FakeSmtpPeer { OfferDsn = true };
        peer.Replies["RCPT:" + Second] = "550 5.1.1 No such user";
        peer.Replies["RCPT:" + Third] = "450 4.2.1 Greylisted";
        var service = lab.Deployment(peer, "feedback@lab.test");

        Assert.Equal(DispatchCycleResult.RetryRecorded, await service.RunOnceAsync(Ct));
        Assert.Equal(new[] { "accepted:250:2.0.0", "rejected:550:5.1.1", "deferred:450:4.2.1" }, await lab.RecipientsAsync(message));
        Assert.Equal(("pending", null, 1), await lab.MessageAsync(message));
        var token = await lab.ScalarAsync<Guid>("SELECT return_path_token FROM email_outbox_deliveries");
        // A permanent 5.1.1 refusal suppresses that address only.
        Assert.Equal(Second, await lab.ScalarAsync<string>("SELECT string_agg(address,',') FROM email_recipient_suppressions"));

        peer.Replies.Remove("RCPT:" + Third);
        await lab.MakeDueAsync();
        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await service.RunOnceAsync(Ct));

        Assert.Equal(new[] { "accepted:250:2.0.0", "rejected:550:5.1.1", "accepted:250:2.0.0" }, await lab.RecipientsAsync(message));
        Assert.Equal(("sent", null, 2), await lab.MessageAsync(message));
        Assert.Equal(new[] { "RCPT TO:<" + Third + ">" },
            peer.Commands.Where(x => x.StartsWith("RCPT", StringComparison.Ordinal)).Skip(3).Select(x => x.Split(" NOTIFY")[0]));
        Assert.Equal(token, await lab.ScalarAsync<Guid>("SELECT return_path_token FROM email_outbox_deliveries"));
        // The headers, Message-ID and Date included, are those of the first attempt.
        var sent = peer.Messages.Select(x => Encoding.ASCII.GetString(x)).Select(x => MimeKit.MimeMessage.Load(
            new MemoryStream(Encoding.ASCII.GetBytes(x)))).ToArray();
        Assert.Equal(sent[0].MessageId, sent[1].MessageId);
        Assert.Equal(3, sent[1].To.Count);
        Assert.Equal(2, peer.Commands.Count(x => x.Contains("ENVID=" + token.ToString("N"), StringComparison.Ordinal)));
    }

    // PostgreSQL sends a large row before it commits the statement that made it.
    private static readonly string Large = string.Concat(Enumerable.Repeat("A long paragraph of the message.\r\n", 900));
    private static readonly UnsubscribeRequest Leave = UnsubscribeRequest.TryCreate("custom", null, "leave@example.com")!;

    private static async Task<Guid> LargeMessageAsync(DeliveryLab lab)
    {
        lab.Body = Large;
        return (await lab.SubmitAsync("large", Leave, First)).MessageId!.Value;
    }

    [Fact]
    public async Task A_claimed_message_is_read_only_once_its_claim_is_committed()
    {
        await using var lab = await LabAsync();
        var message = await LargeMessageAsync(lab);
        await lab.AtClaimCommitAsync("PERFORM pg_sleep(0.5)");
        await using var peer = new FakeSmtpPeer();

        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await lab.Deployment(peer).RunOnceAsync(Ct));

        Assert.Equal(("sent", null, 1), await lab.MessageAsync(message));
        var mime = MimeKit.MimeMessage.Load(new MemoryStream(Assert.Single(peer.Messages)));
        Assert.Equal("<mailto:leave@example.com>", mime.Headers[MimeKit.HeaderId.ListUnsubscribe]);
    }

    [Fact]
    public async Task A_claim_that_does_not_commit_gives_nothing()
    {
        await using var lab = await LabAsync();
        var message = await LargeMessageAsync(lab);
        await lab.AtClaimCommitAsync("RAISE EXCEPTION 'synthetic failure'");

        await Assert.ThrowsAnyAsync<Exception>(() => ((IDeliveryStore)lab.Store).ClaimAsync(Kinds, Ct));

        Assert.Equal(("pending", null, 0), await lab.MessageAsync(message));
        Assert.Equal("pending", (await lab.UnitAsync(message)).State);
    }

    [Theory]
    // What a claim cannot be put together with: the options of the message are not to be read, or its text changed.
    [InlineData("""
        CREATE OR REPLACE FUNCTION rystem_delivery_unsubscribe(uuid,uuid,uuid,uuid)
            RETURNS TABLE (mode smallint, url text, mailto text) LANGUAGE sql STABLE SECURITY DEFINER
            AS $$ SELECT NULL::smallint, NULL::text, NULL::text WHERE false $$
        """)]
    [InlineData("UPDATE email_outbox SET text_body = 'changed'")]
    public async Task A_message_that_cannot_be_put_together_is_left_for_later_and_never_failed(string fault)
    {
        await using var lab = await LabAsync();
        var message = await LargeMessageAsync(lab);
        await lab.ExecuteAsync(fault);
        await using var peer = new FakeSmtpPeer();

        Assert.Equal(DispatchCycleResult.RecoveryRequired, await lab.Deployment(peer).RunOnceAsync(Ct));

        Assert.Equal(0, peer.Connections);
        Assert.Equal(("leased", 1, null), await lab.UnitAsync(message));
        // The lease runs out and the unit waits again, like that of a worker that died.
        await lab.ExecuteAsync("UPDATE email_outbox_deliveries SET lease_until = clock_timestamp()");
        Assert.Equal(DispatchCycleResult.Idle, await lab.Deployment(peer).RunOnceAsync(Ct));
        Assert.Equal(("pending", 1, null), await lab.UnitAsync(message));
    }

    [Fact]
    public async Task Every_recipient_refused_fails_the_message()
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("refused", First, Second);
        await using var peer = new FakeSmtpPeer();
        peer.Replies["RCPT"] = "550 5.7.1 Refused";

        Assert.Equal(DispatchCycleResult.PermanentFailureRecorded, await lab.Deployment(peer).RunOnceAsync(Ct));

        Assert.Equal(("failed", "permanent_failure", 1), await lab.MessageAsync(message));
        Assert.Equal("rejected", (await lab.UnitAsync(message)).State);
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM email_recipient_suppressions"));
    }

    [Fact]
    public async Task Connection_lost_after_the_data_is_uncertain_and_never_retried()
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("ambiguous", First);
        await using var peer = new FakeSmtpPeer { Drop = PeerDrop.FinalReply };
        var service = lab.Deployment(peer);

        Assert.Equal(DispatchCycleResult.UncertainRecorded, await service.RunOnceAsync(Ct));

        Assert.Equal(("uncertain", "handoff_unknown", 1), await lab.MessageAsync(message));
        await lab.ExecuteAsync("UPDATE email_outbox_deliveries SET next_attempt_at=clock_timestamp()-interval '1 day'");
        Assert.Equal(DispatchCycleResult.Idle, await service.RunOnceAsync(Ct));
        Assert.Single(peer.Messages);
    }

    [Fact]
    public async Task Claim_filters_by_kind_and_gives_a_unit_to_one_worker()
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("claim", First);

        Assert.Null(await lab.Store.ClaimAsync([TransportKind.TenantRelay], Ct));
        var claims = await Task.WhenAll(lab.Store.ClaimAsync(Kinds, Ct), lab.SecondStore.ClaimAsync(Kinds, Ct));
        var lease = Assert.Single(claims, x => x is not null)!;

        Assert.Equal((message, TransportKind.PlatformRelay, 1), (lease.Reference.MessageId, lease.Kind, lease.Attempts));
        Assert.Equal(new[] { 1 }, lease.Ordinals);
        Assert.Equal(First, Assert.Single(lease.Message.Submission.Recipients));
        Assert.Equal(("leased", null, 1), await lab.MessageAsync(message));
    }

    [Fact]
    public async Task Only_a_current_lease_completes_with_results_that_its_stage_allows()
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("fence", First, Second);
        var lease = (await lab.Store.ClaimAsync(Kinds, Ct))!;
        var reference = lease.Reference;
        Task<bool> Complete(DeliveryReference target, RecipientState state, params int[] ordinals) => lab.Store.CompleteAsync(
            target, ordinals.Select(x => new RecipientResult(x, state)).ToArray(), "test", TimeSpan.FromMinutes(1), Ct);

        // Before the handoff nothing can have been accepted or have left.
        Assert.False(await Complete(reference, RecipientState.Accepted, 1, 2));
        Assert.False(await Complete(reference, RecipientState.Uncertain, 1, 2));
        Assert.False(await Complete(reference, RecipientState.Deferred, 1));
        Assert.False(await Complete(reference with { LeaseId = Guid.NewGuid() }, RecipientState.Deferred, 1, 2));
        Assert.False(await Complete(reference with { TenantId = Guid.NewGuid() }, RecipientState.Deferred, 1, 2));

        Assert.True(await lab.Store.ReleaseAsync(reference, TimeSpan.Zero, Ct));
        Assert.False(await lab.Store.ReleaseAsync(reference, TimeSpan.Zero, Ct));
        Assert.Equal(("pending", null, 0), await lab.MessageAsync(message));

        var next = (await lab.Store.ClaimAsync(Kinds, Ct))!;
        Assert.Equal(1, next.Attempts);
        var route = (await lab.Store.RouteAsync(next.Reference, Ct))!;
        Assert.Equal((TransportSelectionStatus.Selected, null), (route.Status, route.Relay));
        var revision = await lab.RevisionAsync();
        Assert.Null(await lab.Store.BeginAsync(next.Reference, revision with { KeyId = Guid.NewGuid() }, route.Revision, Ct));
        Assert.Null(await lab.Store.BeginAsync(next.Reference, revision, route.Revision + 1, Ct));
        var begun = (await lab.Store.BeginAsync(next.Reference, revision, route.Revision, Ct))!;
        Assert.Equal(new[] { 1, 2 }, begun.Ordinals);
        Assert.NotEqual(message, begun.FeedbackToken);
        Assert.Equal(("handing_off", null, 1), await lab.MessageAsync(message));
        Assert.Null(await lab.Store.BeginAsync(next.Reference, revision, route.Revision, Ct));
        Assert.False(await lab.Store.ReleaseAsync(next.Reference, TimeSpan.Zero, Ct));
        Assert.True(await lab.ScalarAsync<bool>("SELECT lease_until > clock_timestamp()+interval '6 minutes' FROM email_outbox_deliveries"));
        Assert.True(await Complete(next.Reference, RecipientState.Accepted, 1, 2));
        Assert.False(await Complete(next.Reference, RecipientState.Deferred, 1, 2));
        Assert.Equal(("sent", null, 1), await lab.MessageAsync(message));
    }

    [Fact]
    public async Task Expired_leases_are_recovered_without_repeating_a_handoff()
    {
        await using var lab = await LabAsync();
        var waiting = await lab.EnqueueAsync("waiting", First);
        var claimed = (await lab.Store.ClaimAsync(Kinds, Ct))!;
        await lab.ExecuteAsync("UPDATE email_outbox_deliveries SET lease_until=clock_timestamp()-interval '1 second'");
        Assert.Null(await lab.Store.ClaimAsync(Kinds, Ct));
        Assert.Equal(("pending", 1, null), await lab.UnitAsync(waiting));
        Assert.False(await lab.Store.CompleteAsync(claimed.Reference, [new(1, RecipientState.Deferred)], null,
            TimeSpan.FromMinutes(1), Ct));

        await lab.MakeDueAsync();
        var second = (await lab.Store.ClaimAsync(Kinds, Ct))!;
        var route = (await lab.Store.RouteAsync(second.Reference, Ct))!;
        Assert.NotNull(await lab.Store.BeginAsync(second.Reference, await lab.RevisionAsync(), route.Revision, Ct));
        await lab.ExecuteAsync("UPDATE email_outbox_deliveries SET lease_until=clock_timestamp()-interval '1 second'");
        Assert.False(await lab.Store.CompleteAsync(second.Reference, [new(1, RecipientState.Accepted)], null, TimeSpan.Zero, Ct));
        Assert.Null(await lab.Store.ClaimAsync(Kinds, Ct));

        Assert.Equal(("uncertain", "handoff_unknown", 2), await lab.MessageAsync(waiting));
        Assert.Equal(new[] { "uncertain" }, await lab.RecipientsAsync(waiting));
    }

    [Fact]
    public async Task Retry_window_ends_in_expiry()
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("expiry", First);
        Assert.True(await lab.ScalarAsync<bool>("SELECT expires_at BETWEEN clock_timestamp()+interval '119 hours' "
            + "AND clock_timestamp()+interval '121 hours' FROM email_outbox_deliveries"));
        // A retry is never scheduled beyond the window.
        await lab.ExecuteAsync("UPDATE email_outbox_deliveries SET expires_at=clock_timestamp()+interval '30 seconds'");
        var lease = (await lab.Store.ClaimAsync(Kinds, Ct))!;
        Assert.True(await lab.Store.CompleteAsync(lease.Reference, [new(1, RecipientState.Deferred, 451, "4.3.0")], "relay_reply",
            TimeSpan.FromHours(4), Ct));
        Assert.True(await lab.ScalarAsync<bool>("SELECT next_attempt_at=expires_at FROM email_outbox_deliveries"));

        await lab.ExecuteAsync("UPDATE email_outbox_deliveries SET expires_at=clock_timestamp()-interval '1 second', next_attempt_at=clock_timestamp()+interval '1 hour'");
        Assert.Null(await lab.Store.ClaimAsync(Kinds, Ct));

        Assert.Equal(("failed", "expired", 1), await lab.MessageAsync(message));
        Assert.Equal(("expired", 1, "expired"), await lab.UnitAsync(message));
        Assert.Equal(new[] { "expired:451:4.3.0" }, await lab.RecipientsAsync(message));
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("sender disabled")]
    [InlineData("tenant suspended")]
    public async Task Authorization_is_checked_again_at_every_handoff(string change)
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("revoked", First);
        await using var peer = new FakeSmtpPeer();
        peer.Replies["RCPT"] = "450 4.2.1 Later";
        var service = lab.Deployment(peer);
        Assert.Equal(DispatchCycleResult.RetryRecorded, await service.RunOnceAsync(Ct));

        if (change == "revoked") await lab.Keys.RevokeAsync(lab.Actor, lab.ApiKey, Ct);
        else await lab.ExecuteAsync(change == "sender disabled"
            ? $"UPDATE email_senders SET enabled=false,version=version+1 WHERE id='{lab.SenderId}'"
            : $"UPDATE tenants SET active=false WHERE id='{lab.TenantId}'");
        peer.Replies.Clear();
        await lab.MakeDueAsync();
        await service.RunOnceAsync(Ct);

        Assert.Equal(("failed", "authorization_denied", 2), await lab.MessageAsync(message));
        Assert.Empty(peer.Messages);
    }

    [Fact]
    public async Task Periodic_DNS_refresh_between_attempts_does_not_cancel_the_message()
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("refresh", First);
        await using var peer = new FakeSmtpPeer();
        peer.Replies["RCPT"] = "450 4.2.1 Later";
        var service = lab.Deployment(peer);
        Assert.Equal(DispatchCycleResult.RetryRecorded, await service.RunOnceAsync(Ct));

        await lab.ExecuteAsync("UPDATE email_domains SET verification_version=verification_version+1");
        peer.Replies.Clear();
        await lab.MakeDueAsync();

        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await service.RunOnceAsync(Ct));
        Assert.Equal(("sent", null, 2), await lab.MessageAsync(message));
    }

    [Theory]
    [InlineData("suppressed")]
    [InlineData("bounce hold")]
    public async Task Suppression_before_the_first_handoff_fails_the_whole_message(string change)
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("before", First, Second);
        await lab.ExecuteAsync(change == "suppressed"
            ? $"INSERT INTO email_recipient_suppressions(tenant_id,address,actor_id) VALUES ('{lab.TenantId}','{Second}','{lab.AdminId}')"
            : $"INSERT INTO email_bounce_holds(tenant_id) VALUES ('{lab.TenantId}')");
        await using var peer = new FakeSmtpPeer();

        Assert.Equal(DispatchCycleResult.NotStarted, await lab.Deployment(peer).RunOnceAsync(Ct));

        Assert.Equal(("failed", "recipient_suppressed", 1), await lab.MessageAsync(message));
        Assert.Equal(new[] { "failed", "failed" }, await lab.RecipientsAsync(message));
        Assert.DoesNotContain(peer.Commands, x => x.StartsWith("MAIL", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Suppression_fails_the_message_even_while_the_relay_is_unreachable()
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("unreachable-suppressed", First);
        await lab.ExecuteAsync($"INSERT INTO email_recipient_suppressions(tenant_id,address,actor_id) VALUES ('{lab.TenantId}','{First}','{lab.AdminId}')");
        using var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        var unreachable = lab.Service(new MailKitEmailTransport(new SmtpRelayOptions("127.0.0.1", port, SmtpRelayTls.StartTls)));

        Assert.Equal(DispatchCycleResult.NotStarted, await unreachable.RunOnceAsync(Ct));

        Assert.Equal(("failed", "recipient_suppressed", 1), await lab.MessageAsync(message));
    }

    [Fact]
    public async Task Suppression_after_a_handoff_fails_only_that_recipient()
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("after", First, Second);
        await using var peer = new FakeSmtpPeer();
        peer.Replies["RCPT"] = "450 4.2.1 Later";
        var service = lab.Deployment(peer);
        Assert.Equal(DispatchCycleResult.RetryRecorded, await service.RunOnceAsync(Ct));
        await lab.ExecuteAsync($"INSERT INTO email_recipient_suppressions(tenant_id,address,actor_id) VALUES ('{lab.TenantId}','{Second}','{lab.AdminId}')");
        peer.Replies.Clear();
        await lab.MakeDueAsync();

        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await service.RunOnceAsync(Ct));

        Assert.Equal(new[] { "accepted:250:2.0.0", "failed:450:4.2.1" }, await lab.RecipientsAsync(message));
        Assert.Equal(("sent", null, 2), await lab.MessageAsync(message));
        Assert.Single(peer.Commands, x => x == "RCPT TO:<" + Second + ">");
    }

    [Fact]
    public async Task Tenant_relay_authenticates_with_the_saved_password_and_has_no_fallback()
    {
        await using var lab = await LabAsync(selected: null);
        await using var peer = new FakeSmtpPeer();
        await using var deployment = new FakeSmtpPeer();
        await lab.SaveTenantRelayAsync(peer.Port);
        var message = await lab.EnqueueAsync("tenant", First);
        var service = lab.Service(new MailKitEmailTransport(
            new SmtpRelayOptions("localhost", deployment.Port, SmtpRelayTls.StartTls),
            new SafeSocketConnector(new FakeHostResolver()), peer.Trust));

        // A later change of selection does not move a message to another relay.
        await lab.SelectAsync(TransportKind.PlatformRelay);
        // Disallowed by the platform: it waits and is not sent through anything else.
        await lab.ExecuteAsync($"INSERT INTO email_transport_policies(tenant_id,allow_tenant_relay,revision) VALUES ('{lab.TenantId}',false,1)");
        Assert.Equal(DispatchCycleResult.RetryRecorded, await service.RunOnceAsync(Ct));
        Assert.Equal(("pending", 1, "transport_not_allowed"), await lab.UnitAsync(message));
        Assert.Equal(0, peer.Connections + deployment.Connections);

        await lab.ExecuteAsync("UPDATE email_transport_policies SET allow_tenant_relay=true,revision=2");
        await lab.MakeDueAsync();
        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await service.RunOnceAsync(Ct));

        Assert.Equal(0, deployment.Connections);
        var auth = Assert.Single(peer.Commands, x => x.StartsWith("AUTH PLAIN ", StringComparison.Ordinal));
        Assert.Equal("\0tenant-user\0" + DeliveryLab.RelayPassword, Encoding.UTF8.GetString(Convert.FromBase64String(auth[11..])));
    }

    [Fact]
    public async Task Saved_platform_relay_replaces_the_deployment_relay()
    {
        await using var lab = await LabAsync();
        await using var portal = new FakeSmtpPeer();
        await using var deployment = new FakeSmtpPeer();
        await lab.SavePlatformRelayAsync(portal.Port);
        var message = await lab.EnqueueAsync("portal", First);
        var service = lab.Service(new MailKitEmailTransport(
            new SmtpRelayOptions("localhost", deployment.Port, SmtpRelayTls.StartTls),
            new SafeSocketConnector(new FakeHostResolver()), portal.Trust));

        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await service.RunOnceAsync(Ct));

        Assert.Equal((1, 0), (portal.Connections, deployment.Connections));
        Assert.Equal("sent", (await lab.MessageAsync(message)).State);
    }

    [Fact]
    public async Task Worker_role_holds_only_the_delivery_functions()
    {
        await using var lab = await LabAsync();
        await using var store = new PostgresDeliveryStore(lab.WorkerConnection);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ClaimAsync(Kinds, Ct));
        await store.ValidateAsync(lab.Source, lab.Database, Ct);
        Assert.True(await lab.ScalarAsync<bool>("SELECT count(*)=0 FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace "
            + $"WHERE n.nspname='{schema}' AND p.proname LIKE 'rystem_api_key_outbox_worker_%'"));
        await using (var db = new NpgsqlConnection(lab.WorkerConnection))
        {
            await db.OpenAsync();
            await using var denied = new NpgsqlCommand("SELECT * FROM email_outbox_deliveries", db);
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,
                (await Assert.ThrowsAsync<PostgresException>(() => denied.ExecuteScalarAsync())).SqlState);
        }
        var role = new NpgsqlConnectionStringBuilder(lab.WorkerConnection).Username;
        await lab.ExecuteAsync($"GRANT SELECT ON email_outbox_recipients TO {role}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ValidateAsync(lab.Source, lab.Database, Ct));
    }

    [Fact]
    public async Task Feedback_and_bounces_reach_only_recipients_that_were_handed_over()
    {
        await using var lab = await LabAsync();
        var message = await lab.EnqueueAsync("feedback", First, Second);
        await using var peer = new FakeSmtpPeer();
        peer.Replies["RCPT:" + Second] = "550 5.7.1 Refused";
        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await lab.Deployment(peer).RunOnceAsync(Ct));
        var token = await lab.ScalarAsync<Guid>("SELECT return_path_token FROM email_outbox_deliveries");

        Assert.Equal(First, await lab.ScalarAsync<string>($"SELECT array_to_string(recipients,',') FROM rystem_api_key_feedback_resolve('{token}')"));
        Assert.Equal(0, await lab.ScalarAsync<int>($"SELECT rystem_api_key_bounce_record('{lab.TenantId}','{message}','{Second}',2)"));
        Assert.Equal(1, await lab.ScalarAsync<int>($"SELECT rystem_api_key_bounce_record('{lab.TenantId}','{message}','{First}',2)"));

        await lab.ExecuteAsync("UPDATE email_outbox SET completed_at=clock_timestamp()-interval '31 days'");
        await lab.ExecuteAsync("SELECT * FROM rystem_api_key_outbox_retention()");
        Assert.True(await lab.ScalarAsync<bool>("SELECT bool_and(return_path_token IS NULL) FROM email_outbox_deliveries"));
        await lab.ExecuteAsync("UPDATE email_outbox SET completed_at=clock_timestamp()-interval '91 days'");
        await lab.ExecuteAsync("SELECT * FROM rystem_api_key_outbox_retention()");
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT (SELECT count(*) FROM email_outbox_deliveries)+(SELECT count(*) FROM email_outbox_recipients)"));
    }
}
