using MimeKit;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Direct delivery through the restricted functions: units, readiness, sending addresses, limits and checks
/// (002-US-02, 002-US-03).</summary>
[Collection("DKIM signing")]
public sealed class DirectDeliveryStoreTests : PostgresHostFixture
{
    private const string First = "first@example.org", Second = "second@example.org", Third = "third@example.net";
    private static CancellationToken Ct => CancellationToken.None;

    private Task<DirectLab> LabAsync(bool checkedAddress = true) => DirectLab.CreateAsync(ScopedConnection, schema, checkedAddress);

    [Fact]
    public async Task Direct_mail_has_one_unit_for_every_recipient()
    {
        await using var direct = await LabAsync();
        var message = await direct.Lab.EnqueueAsync("units", First, Second, Third);
        Assert.Equal("3:3:3", await direct.Lab.ScalarAsync<string>($"""
            SELECT concat_ws(':',count(*),count(DISTINCT d.id),count(*) FILTER (WHERE d.kind=3))
            FROM email_outbox_deliveries d JOIN email_outbox_recipients r
                ON r.tenant_id=d.tenant_id AND r.message_id=d.message_id AND r.delivery_id=d.id
            WHERE d.message_id='{message}'
            """));
        // A relay still sends every recipient in one unit.
        await direct.Lab.SelectAsync(TransportKind.PlatformRelay);
        var relayed = await direct.Lab.EnqueueAsync("relayed", First, Second);
        Assert.Equal(1L, await direct.Lab.ScalarAsync<long>($"SELECT count(*) FROM email_outbox_deliveries WHERE message_id='{relayed}'"));
    }

    [Fact]
    public async Task Direct_mail_is_refused_until_the_sender_domain_is_ready()
    {
        await using var direct = await LabAsync();
        var lab = direct.Lab;
        async Task<OutboxEnqueueStatus> SubmitAsync(string name) => (await lab.SubmitAsync(name, First)).Status;

        await lab.ExecuteAsync("DELETE FROM email_sender_readiness");
        Assert.Equal(OutboxEnqueueStatus.SenderDomainNotReady, await SubmitAsync("unchecked"));
        await direct.ReadyAsync("{return_mx}");
        Assert.Equal(OutboxEnqueueStatus.SenderDomainNotReady, await SubmitAsync("missing"));
        await direct.ReadyAsync();
        await lab.ExecuteAsync("UPDATE email_sender_readiness SET checked_at=clock_timestamp()-interval '25 hours'");
        Assert.Equal(OutboxEnqueueStatus.SenderDomainNotReady, await SubmitAsync("stale"));
        await direct.ReadyAsync();
        await lab.ExecuteAsync("UPDATE email_direct_settings SET checks_revision=checks_revision+1");
        Assert.Equal(OutboxEnqueueStatus.SenderDomainNotReady, await SubmitAsync("platform-changed"));
        await direct.ReadyAsync();
        await lab.ExecuteAsync("UPDATE email_dkim_keys SET publication_verified_until=clock_timestamp()-interval '1 second'");
        Assert.Equal(OutboxEnqueueStatus.SenderDomainNotReady, await SubmitAsync("dkim-lapsed"));
        await lab.ExecuteAsync("UPDATE email_dkim_keys SET publication_verified_until=clock_timestamp()+interval '1 hour'");
        Assert.Equal(OutboxEnqueueStatus.Enqueued, await SubmitAsync("ready"));

        await lab.ExecuteAsync("UPDATE email_direct_settings SET enabled=false");
        Assert.Equal(OutboxEnqueueStatus.TransportNotConfigured, await SubmitAsync("disabled"));
    }

    [Fact]
    public async Task A_portal_test_message_is_sent_directly_only_from_a_ready_domain()
    {
        await using var direct = await LabAsync();
        var service = new PortalTestSendService(new PostgresMessageQueryStore(direct.Lab.Database),
            new Rystem.CommunicationServices.Domains.Email.DomainAdmissionPolicy(allowTestDomains: true), TimeProvider.System);
        async Task<TestSendStatus> SendAsync() =>
            (await service.SendAsync(direct.Lab.Actor, direct.Lab.SenderId, First, Ct)).Status;

        await direct.ReadyAsync("{spf}");
        Assert.Equal(TestSendStatus.SenderDomainNotReady, await SendAsync());
        await direct.ReadyAsync();
        Assert.Equal(TestSendStatus.Enqueued, await SendAsync());
        Assert.Equal(3L, await direct.Lab.ScalarAsync<long>("SELECT kind::bigint FROM email_outbox_deliveries"));
    }

    [Fact]
    public async Task A_recipient_is_sent_from_a_reserved_address_with_the_same_headers_at_every_attempt()
    {
        await using var direct = await LabAsync();
        var message = await direct.Lab.EnqueueAsync("send", First);
        var transport = new ScriptedTransport { Outcome = RecipientState.Deferred };
        var service = direct.Service(transport);

        Assert.Equal(DispatchCycleResult.RetryRecorded, await service.RunOnceAsync(Ct));
        await Task.Delay(1100);
        await direct.Lab.MakeDueAsync();
        transport.Outcome = RecipientState.Accepted;
        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await service.RunOnceAsync(Ct));

        var route = transport.Requests[0].Direct;
        Assert.NotNull(route);
        Assert.Equal((DirectLab.LocalAddress, DirectLab.PublicAddress, DirectLab.Ehlo, "bounce"),
            (route.LocalAddress.ToString(), route.PublicAddress.ToString(), route.EhloName, route.ReturnPathLabel));
        Assert.Null(transport.Requests[0].Relay);
        var created = await direct.Lab.ScalarAsync<DateTime>($"SELECT created_at FROM email_outbox WHERE id='{message}'");
        var sent = transport.Requests.Select(x => MimeMessage.Load(new MemoryStream(x.Email.CopyMime()))).ToArray();
        Assert.All(sent, x => Assert.Equal(new DateTimeOffset(created, TimeSpan.Zero).ToUnixTimeSeconds(), x.Date.ToUnixTimeSeconds()));
        Assert.Equal(sent[0].MessageId, sent[1].MessageId);
        Assert.All(sent, x => Assert.True(x.Headers.Contains(HeaderId.DkimSignature)));
        Assert.Equal(transport.Grants[0].FeedbackToken, transport.Grants[1].FeedbackToken);
        Assert.Equal("accepted:2:unverified", await direct.Lab.ScalarAsync<string>(
            "SELECT concat_ws(':',state,attempts,tls) FROM email_outbox_deliveries WHERE sending_address_id IS NOT NULL"));
        Assert.Equal("2:2", await direct.Lab.ScalarAsync<string>(
            "SELECT concat_ws(':',count(released_at),count(handed_off_at)) FROM email_direct_attempts"));
    }

    [Theory]
    [InlineData("destination_sessions")]
    [InlineData("destination_per_minute")]
    [InlineData("address_sessions")]
    [InlineData("tenant_concurrent")]
    [InlineData("tenant_per_minute")]
    public async Task A_limit_reached_makes_mail_wait_without_counting_an_attempt(string limit)
    {
        await using var direct = await LabAsync();
        await direct.Lab.ExecuteAsync($"UPDATE email_direct_settings SET {limit}=1");
        await direct.Lab.EnqueueAsync("limit", First, Second);

        var first = await direct.ReserveAsync();
        Assert.NotNull(first.Reservation.Route);
        var second = await direct.ReserveAsync();
        Assert.Null(second.Reservation.Route);
        Assert.Equal("leased:1 pending:0:rate_limited", await direct.WaitingAsync());

        // A rate per minute also counts what has finished; a session limit does not.
        Assert.True(await direct.Host.FinishAsync(first.Reference, null, false, Ct));
        await direct.Lab.MakeDueAsync();
        var third = await direct.ReserveAsync();
        Assert.Equal(limit.EndsWith("per_minute", StringComparison.Ordinal), third.Reservation.Route is null);
    }

    [Fact]
    public async Task A_session_of_a_host_that_stopped_is_freed_when_its_reservation_expires()
    {
        await using var direct = await LabAsync();
        await direct.Lab.ExecuteAsync("UPDATE email_direct_settings SET destination_sessions=1");
        await direct.Lab.EnqueueAsync("crash", First, Second);
        Assert.NotNull((await direct.ReserveAsync()).Reservation.Route);
        await direct.Lab.ExecuteAsync("UPDATE email_direct_attempts SET expires_at=clock_timestamp()-interval '1 second'");
        Assert.NotNull((await direct.ReserveAsync()).Reservation.Route);
    }

    [Fact]
    public async Task A_new_address_keeps_to_its_daily_warm_up_cap()
    {
        await using var direct = await LabAsync();
        await direct.Lab.ExecuteAsync("""
            UPDATE email_direct_settings SET warmup_caps='{1,5}';
            UPDATE email_direct_addresses SET warmup_started_on=(clock_timestamp() AT TIME ZONE 'utc')::date
            """);
        await direct.Lab.EnqueueAsync("warm", First, Second);
        var service = direct.Service(new ScriptedTransport());
        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await service.RunOnceAsync(Ct));
        Assert.Equal(DispatchCycleResult.NotStarted, await service.RunOnceAsync(Ct));
        Assert.Equal("accepted:1 pending:0:warmup_limit", await direct.WaitingAsync());

        // The second day allows five.
        await direct.Lab.ExecuteAsync("UPDATE email_direct_addresses SET warmup_started_on=warmup_started_on-1");
        await direct.Lab.MakeDueAsync();
        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await service.RunOnceAsync(Ct));
    }

    [Fact]
    public async Task A_destination_that_asks_to_slow_down_is_left_alone_for_a_while()
    {
        await using var direct = await LabAsync();
        await direct.Lab.EnqueueAsync("throttle", First, Second, Third);
        var service = direct.Service(new ScriptedTransport { Outcome = RecipientState.Deferred, Throttled = true });
        Assert.Equal(DispatchCycleResult.RetryRecorded, await service.RunOnceAsync(Ct));
        Assert.True(await direct.Lab.ScalarAsync<bool>(
            "SELECT bool_and(until_at>clock_timestamp()+interval '4 minutes') FROM email_direct_cooldowns"));
        // The other recipient of that domain waits; the other domain does not.
        var results = new[] { await service.RunOnceAsync(Ct), await service.RunOnceAsync(Ct) };
        Assert.Equal([DispatchCycleResult.RetryRecorded, DispatchCycleResult.NotStarted], results.Order());
        Assert.Contains("pending:0:destination_cooldown", await direct.WaitingAsync());
    }

    [Theory]
    [InlineData("UPDATE email_transport_policies SET direct_paused=true", "direct_paused")]
    [InlineData("UPDATE email_direct_settings SET enabled=false", "direct_disabled")]
    [InlineData("UPDATE email_direct_addresses SET paused=true", "no_sending_address")]
    [InlineData("UPDATE email_direct_addresses SET enabled=false", "no_sending_address")]
    [InlineData("UPDATE email_delivery_preflights SET checked_at=clock_timestamp()-interval '25 hours'", "no_sending_address")]
    [InlineData("UPDATE email_delivery_preflights SET passed=false", "no_sending_address")]
    [InlineData("UPDATE email_direct_addresses SET checks_revision=checks_revision+1", "no_sending_address")]
    [InlineData("UPDATE email_direct_settings SET checks_revision=checks_revision+1", "sender_domain_not_ready")]
    [InlineData("UPDATE email_sender_readiness SET missing='{spf}'", "sender_domain_not_ready")]
    public async Task Queued_mail_waits_while_it_may_not_be_sent(string change, string reason)
    {
        await using var direct = await LabAsync();
        await direct.Lab.EnqueueAsync("wait", First);
        await direct.Lab.ExecuteAsync(change);
        var transport = new ScriptedTransport();
        Assert.Equal(DispatchCycleResult.NotStarted, await direct.Service(transport).RunOnceAsync(Ct));
        Assert.Empty(transport.Requests);
        Assert.Equal("pending:0:" + reason, await direct.WaitingAsync());
    }

    [Fact]
    public async Task The_limit_of_an_organization_counts_across_delivery_hosts()
    {
        await using var direct = await LabAsync();
        await direct.Lab.ExecuteAsync("UPDATE email_direct_settings SET tenant_concurrent=1");
        await direct.Lab.ExecuteAsync("""
            INSERT INTO email_direct_addresses(public_address,local_address,ehlo_name,static_confirmed)
                VALUES ('198.51.100.8','10.1.1.1','out2.platform.test',true);
            INSERT INTO email_delivery_preflights(node,address_id,checked_at,address_revision,checks_revision,passed)
                SELECT 'node-2',a.id,clock_timestamp(),a.checks_revision,s.checks_revision,true
                FROM email_direct_addresses a, email_direct_settings s WHERE a.local_address='10.1.1.1'
            """);
        await direct.Lab.EnqueueAsync("shared", First, Second);
        var other = new DeliveryNode("node-2", [System.Net.IPAddress.Parse("10.1.1.1")]);

        Assert.NotNull((await direct.ReserveAsync()).Reservation.Route);
        var lease = (await direct.Host.ClaimAsync([TransportKind.Direct], Ct))!;
        Assert.Null((await direct.Host.ReserveAsync(lease.Reference, other, Ct))!.Route);

        Assert.Equal("leased:1 pending:0:rate_limited", await direct.WaitingAsync());
    }

    // Replicas are named after their pod, so hosts come and go.
    [Fact]
    public async Task The_checks_of_a_host_that_is_gone_are_forgotten_after_a_week()
    {
        await using var direct = await LabAsync();
        await direct.Lab.ExecuteAsync("""
            INSERT INTO email_delivery_preflights(node,address_id,checked_at)
                SELECT n.name,a.id,clock_timestamp()-n.age FROM email_direct_addresses a,
                    (VALUES ('pod-gone',interval '8 days'),('pod-recent',interval '1 day')) n(name,age)
            """);

        await direct.Host.HeartbeatAsync(direct.Node, [TransportKind.Direct], Ct);

        Assert.Equal("node-1,pod-recent",
            await direct.Lab.ScalarAsync<string>("SELECT string_agg(node,',' ORDER BY node) FROM email_delivery_preflights"));
    }

    [Fact]
    public async Task A_host_without_a_usable_address_takes_direct_mail_only_when_no_live_host_has_one()
    {
        await using var direct = await LabAsync();
        var other = new DeliveryNode("node-2", direct.Node.LocalAddresses);
        Task<bool> Ready(DeliveryNode node) => direct.Host.DirectReadyAsync(node, Ct);
        await direct.Host.HeartbeatAsync(direct.Node, [TransportKind.Direct], Ct);
        await direct.Host.HeartbeatAsync(other, [TransportKind.Direct], Ct);

        Assert.True(await Ready(direct.Node));
        Assert.False(await Ready(other));

        await direct.Lab.ExecuteAsync("UPDATE email_delivery_nodes SET seen_at=clock_timestamp()-interval '3 minutes' WHERE name='node-1'");
        // Nobody alive can send it: whoever claims the mail records why it waits.
        Assert.True(await Ready(other));
    }

    [Fact]
    public async Task A_host_uses_only_the_addresses_bound_to_it()
    {
        await using var direct = await LabAsync();
        await direct.Lab.EnqueueAsync("owner", First);
        var other = new DeliveryNode("node-2", [System.Net.IPAddress.Parse("10.1.1.1")]);
        var lease = (await direct.Host.ClaimAsync([TransportKind.Direct], Ct))!;
        Assert.Null((await direct.Host.ReserveAsync(lease.Reference, other, Ct))!.Route);
        Assert.Equal("pending:0:no_sending_address", await direct.WaitingAsync());
    }

    [Theory]
    [InlineData("UPDATE email_transport_policies SET direct_paused=true")]
    [InlineData("UPDATE email_direct_addresses SET paused=true")]
    [InlineData("UPDATE email_delivery_preflights SET passed=false")]
    [InlineData("UPDATE email_sender_readiness SET missing='{dmarc}'")]
    [InlineData("UPDATE email_direct_settings SET enabled=false")]
    public async Task What_lapses_during_the_session_setup_stops_the_handoff(string change)
    {
        await using var direct = await LabAsync();
        await direct.Lab.EnqueueAsync("lapse", First);
        var transport = new ScriptedTransport { BeforeFence = () => direct.Lab.ExecuteAsync(change) };
        // Recorded as a retry: the attempt reached the fence, and nothing was sent.
        Assert.Equal(DispatchCycleResult.RetryRecorded, await direct.Service(transport).RunOnceAsync(Ct));
        Assert.Single(transport.Requests);
        Assert.Empty(transport.Grants);
        Assert.Equal("pending:1:not_started", await direct.WaitingAsync());
        Assert.True(await direct.Lab.ScalarAsync<bool>(
            "SELECT bool_and(released_at IS NOT NULL AND handed_off_at IS NULL) FROM email_direct_attempts"));
    }

    [Fact]
    public async Task An_address_passes_only_with_all_checks_of_the_current_settings()
    {
        await using var direct = await LabAsync(checkedAddress: false);
        await direct.Host.HeartbeatAsync(direct.Node, [TransportKind.Direct], Ct);
        var due = Assert.Single(await direct.Host.ClaimPreflightAsync(direct.Node, Ct));
        Assert.Equal((DirectLab.PublicAddress, DirectLab.Ehlo, "mx.platform.test", "spf.platform.test"),
            (due.PublicAddress.ToString(), due.EhloName, due.BounceHost, due.SpfInclude));
        Assert.Equal("mail.test", due.Signing?.DomainName);
        Assert.Contains("zen.spamhaus.org", due.Blocklists);
        // Claimed checks are not handed out twice.
        Assert.Empty(await direct.Host.ClaimPreflightAsync(direct.Node, Ct));
        Assert.True(await direct.Host.CompletePreflightAsync(direct.Node, due, DirectLab.Checks(PreflightOutcome.Inconclusive), Ct));
        Assert.False(await direct.Lab.ScalarAsync<bool>("SELECT passed FROM email_delivery_preflights"));
        Assert.Empty(await direct.Host.ClaimPreflightAsync(direct.Node, Ct));

        await direct.Lab.ExecuteAsync("UPDATE email_direct_settings SET preflight_requested_at=clock_timestamp()");
        var again = Assert.Single(await direct.Host.ClaimPreflightAsync(direct.Node, Ct));
        Assert.True(await direct.Host.CompletePreflightAsync(direct.Node, again, DirectLab.Checks().Skip(1).ToArray(), Ct));
        Assert.False(await direct.Lab.ScalarAsync<bool>("SELECT passed FROM email_delivery_preflights"));

        await direct.Lab.ExecuteAsync("UPDATE email_direct_settings SET preflight_requested_at=clock_timestamp()");
        var third = Assert.Single(await direct.Host.ClaimPreflightAsync(direct.Node, Ct));
        // A change while the checks ran makes their result worthless.
        await direct.Lab.ExecuteAsync("UPDATE email_direct_addresses SET checks_revision=checks_revision+1");
        Assert.False(await direct.Host.CompletePreflightAsync(direct.Node, third, DirectLab.Checks(), Ct));
        var fourth = Assert.Single(await direct.Host.ClaimPreflightAsync(direct.Node, Ct));
        Assert.True(await direct.Host.CompletePreflightAsync(direct.Node, fourth, DirectLab.Checks(), Ct));
        Assert.True(await direct.Lab.ScalarAsync<bool>("SELECT passed FROM email_delivery_preflights"));
        Assert.Equal("node-1", await direct.Lab.ScalarAsync<string>("SELECT string_agg(name,',') FROM email_delivery_nodes"));
    }

    [Fact]
    public async Task A_delivery_host_and_the_web_dispatcher_hold_different_capabilities()
    {
        await using var direct = await LabAsync();
        await using var signing = Npgsql.NpgsqlDataSource.Create(direct.Lab.SigningConnection);
        await using var dispatcherAsHost = new PostgresDeliveryStore(direct.Lab.WorkerConnection);
        await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcherAsHost.ValidateHostAsync(signing, Ct));
        await using var hostAsDispatcher = new PostgresDeliveryStore(direct.HostConnection);
        await Assert.ThrowsAsync<InvalidOperationException>(() => hostAsDispatcher.ValidateAsync(direct.Lab.Source, direct.Lab.Database, Ct));
    }
}
