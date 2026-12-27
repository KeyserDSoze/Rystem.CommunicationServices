using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Rystem.CommunicationServices.MailHost.Tests;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Spam complaints of mailbox providers, against the real database functions (002-AC-17, 004-AC-16).</summary>
[Collection("DKIM signing")]
public sealed class ComplaintTests : PostgresHostFixture
{
    internal const string MxFunctions = "rystem_feedback_accepts(text), rystem_feedback_record(uuid,text,text,boolean,integer), " +
        "rystem_feedback_complaint_policy(), rystem_feedback_complaint(uuid,text,uuid,text,text[],text,text)";
    private const string Fbl = "fbl@mx.platform.test", First = "first@example.org", Second = "second@example.net";
    private static CancellationToken Ct => CancellationToken.None;

    /// <summary>Complaint intake for tests of other reports: nothing is listed, so no complaint counts.</summary>
    internal static ComplaintService Complaints(PostgresReturnPathStore store) => new(store,
        new MimeKitAbuseReportReader(), new MimeKitFeedbackSignatures(new FakeDns(), TimeProvider.System), new Observed());

    private sealed class Observed : IComplaintObserver
    {
        public List<string> Answers { get; } = [];
        public void Answered(ComplaintAnswer answer, IReadOnlyList<string> signers) =>
            Answers.Add(string.Join(":", answer, string.Join(",", signers)));
    }

    private sealed class Mailbox : IAsyncDisposable
    {
        public required DeliveryLab Lab { get; init; }
        public required DirectLab? Direct { get; init; }
        public required PostgresReturnPathStore Store { get; init; }
        public required FeedbackReportService Service { get; init; }
        public required FeedbackSigner Signer { get; init; }
        public required Observed Observed { get; init; }
        private int messages;

        public async ValueTask DisposeAsync()
        {
            Signer.Dispose();
            await Store.DisposeAsync();
            if (Direct is not null) await Direct.DisposeAsync();
            else await Lab.DisposeAsync();
        }

        public async Task<Guid> SendAsync(params string[] recipients)
        {
            var message = await Lab.EnqueueAsync("m" + ++messages, recipients);
            var service = Direct?.Service(new ScriptedTransport()) ?? Lab.Service(new ScriptedTransport());
            while (await service.RunOnceAsync(Ct) != DispatchCycleResult.Idle) { }
            return message;
        }

        public Task<FeedbackResult> HandleAsync(byte[] report, string address = Fbl) =>
            Service.HandleAsync(address, new MemoryStream(report), Ct);

        /// <summary>A signed report naming this recipient of that message.</summary>
        public Task<FeedbackResult> ComplainAsync(Guid message, string recipient = First) =>
            HandleAsync(Signer.Sign(SyntheticArf.Named(Fbl, SyntheticArf.Original(message), recipient)));

        /// <summary>Suppressions as "address:releasable:complaint", then complaints/recipients counted.</summary>
        public Task<string> StateAsync() => Lab.ScalarAsync<string>("""
            SELECT concat_ws(' ',
                (SELECT string_agg(address || ':' || release_allowed || ':' || complaint, ',' ORDER BY address)
                    FROM email_recipient_suppressions),
                (SELECT COALESCE(sum(complaints), 0) || '/' || COALESCE(sum(sample), 0) FROM email_sending_outcomes))
            """);

        /// <summary>Complaint events as "recipient index:reason".</summary>
        public Task<string> EventsAsync() => Lab.ScalarAsync<string>("""
            SELECT string_agg(concat_ws(':', COALESCE(recipient_index::text, '-'), reason), ' ' ORDER BY sequence)
            FROM email_events WHERE type = 'email.complained'
            """);
    }

    private async Task<Mailbox> CreateAsync(bool direct = true)
    {
        DirectLab? host = null;
        DeliveryLab lab;
        if (direct)
        {
            host = await DirectLab.CreateAsync(ScopedConnection, schema);
            lab = host.Lab;
        }
        else
        {
            lab = await DeliveryLab.CreateAsync(ScopedConnection, schema);
            await lab.ExecuteAsync("UPDATE email_direct_settings SET bounce_host='mx.platform.test'");
        }
        await lab.ExecuteAsync($"""
            UPDATE email_direct_settings SET feedback_providers = ARRAY['{SyntheticArf.Yahoo}','hotmail.com staff@hotmail.com'];
            UPDATE email_sending_controls SET standard=true WHERE tenant_id='{lab.TenantId}'
            """);
        var store = new PostgresReturnPathStore(await lab.RoleAsync(MxFunctions));
        await store.ValidateAsync(Ct);
        var signer = new FeedbackSigner();
        var dns = signer.Publish(new FakeDns());
        var observed = new Observed();
        var complaints = new ComplaintService(store, new MimeKitAbuseReportReader(),
            new MimeKitFeedbackSignatures(dns, TimeProvider.System), observed);
        return new()
        {
            Lab = lab, Direct = host, Store = store, Signer = signer, Observed = observed,
            Service = new(store, new InternetDeliveryReportReader(), complaints)
        };
    }

    [Theory]
    [InlineData(Fbl, true)]
    [InlineData("FBL@MX.Platform.Test", true)]
    [InlineData("fbl@bounce.mail.test", false)]
    [InlineData("fbl@mail.test", false)]
    [InlineData("fbl@mx.other.test", false)]
    [InlineData("postmaster@mx.platform.test", false)]
    public async Task Complaint_reports_are_taken_at_fbl_of_the_bounce_host_only(string address, bool accepted)
    {
        await using var box = await CreateAsync();
        Assert.Equal(accepted, await box.Service.AcceptsRecipientAsync(address, Ct));
    }

    [Fact]
    public async Task A_signed_complaint_suppresses_for_good_records_an_event_and_counts_once()
    {
        await using var box = await CreateAsync();
        var message = await box.SendAsync(First);
        Assert.Equal("0/1", await box.StateAsync());

        Assert.Equal(FeedbackResult.Applied, await box.ComplainAsync(message, "First@EXAMPLE.org"));
        Assert.Equal("first@example.org:false:true 1/1", await box.StateAsync());
        Assert.Equal("0:complaint", await box.EventsAsync());
        Assert.Equal(message, await box.Lab.ScalarAsync<Guid>("SELECT source_message_id FROM email_recipient_suppressions"));
        Assert.Equal("sent", (await box.Lab.MessageAsync(message)).State);

        // The same report again, or another one about the same, changes nothing.
        Assert.Equal(FeedbackResult.Applied, await box.ComplainAsync(message));
        Assert.Equal("first@example.org:false:true 1/1", await box.StateAsync());
        Assert.Equal("0:complaint", await box.EventsAsync());
        Assert.Equal(["Recorded:arf.mail.yahoo.com", "Repeated:arf.mail.yahoo.com"], box.Observed.Answers);
        // Nothing more goes to that address.
        Assert.Equal(OutboxEnqueueStatus.RecipientSuppressed, (await box.Lab.SubmitAsync("again", First)).Status);

        var entry = Assert.Single((await new PostgresRecipientSuppressionStore(box.Lab.Database)
            .ListAsync(box.Lab.Actor, null, 50, Ct)).Entries!);
        Assert.Equal((First, true, false), (entry.Address, entry.IsComplaint, entry.CanRelease));
        Assert.False(entry.IsHardBounce);
    }

    [Fact]
    public async Task A_report_nobody_vouches_for_changes_nothing()
    {
        await using var box = await CreateAsync();
        var message = await box.SendAsync(First);
        var report = SyntheticArf.Named(Fbl, SyntheticArf.Original(message));
        using var stranger = new FeedbackSigner("isp.test");
        using var forger = new FeedbackSigner();

        Assert.Equal(FeedbackResult.Ignored, await box.HandleAsync(report));
        Assert.Equal(FeedbackResult.Ignored, await box.HandleAsync(stranger.Sign(report)));
        Assert.Equal(FeedbackResult.Ignored, await box.HandleAsync(forger.Sign(report)));
        Assert.Equal("0/1", await box.StateAsync());
        Assert.Null(await box.EventsAsync());
        Assert.Equal(["NotSigned:", "NotSigned:isp.test", "NotSigned:arf.mail.yahoo.com"], box.Observed.Answers);

        // Nobody listed: a genuine report counts for nothing either.
        await box.Lab.ExecuteAsync("UPDATE email_direct_settings SET feedback_providers = '{}'");
        Assert.Equal(FeedbackResult.Ignored, await box.HandleAsync(box.Signer.Sign(report)));
        Assert.Equal("0/1", await box.StateAsync());
    }

    [Fact]
    public async Task A_report_about_mail_the_platform_did_not_send_changes_nothing()
    {
        await using var box = await CreateAsync();
        var message = await box.SendAsync(First);
        async Task Ignored(string original)
        {
            Assert.Equal(FeedbackResult.Ignored,
                await box.HandleAsync(box.Signer.Sign(SyntheticArf.Named(Fbl, original))));
            Assert.Equal("0/1", await box.StateAsync());
        }

        await Ignored(SyntheticArf.Original(Guid.NewGuid()));
        await Ignored(SyntheticArf.Original(message, messageId: SyntheticArf.MessageId(message, "other.test")));
        await Ignored(SyntheticArf.Original(message, from: "Someone <someone@other.test>"));
        await Ignored(SyntheticArf.Original(message, messageId: "<own-id@client.test>",
            returnPath: "b+0123456789abcdef0123456789abcdef@bounce.mail.test"));
        Assert.Equal(FeedbackResult.Ignored, await box.HandleAsync(box.Signer.Sign(SyntheticDsn.AutoReply(Fbl))));
        Assert.Equal(FeedbackResult.Ignored, await box.HandleAsync(box.Signer.Sign(
            SyntheticDsn.Postfix(Fbl, SyntheticDsn.Group(First)))));

        // Queued but never handed over, and older than the 30 days feedback is taken for.
        var queued = await box.Lab.EnqueueAsync("queued", Second);
        await Ignored(SyntheticArf.Original(queued));
        await box.Lab.ExecuteAsync($"""
            UPDATE email_outbox SET completed_at = clock_timestamp() - interval '721 hours' WHERE id = '{message}'
            """);
        await Ignored(SyntheticArf.Original(message));
    }

    [Fact]
    public async Task With_the_recipient_hidden_the_only_recipient_is_the_one()
    {
        await using var box = await CreateAsync();
        var message = await box.SendAsync(First);
        using var microsoft = new FeedbackSigner("hotmail.com");
        var service = new FeedbackReportService(box.Store, new InternetDeliveryReportReader(), new(box.Store,
            new MimeKitAbuseReportReader(), new MimeKitFeedbackSignatures(microsoft.Publish(new FakeDns()),
                TimeProvider.System), box.Observed));

        Assert.Equal(FeedbackResult.Applied, await service.HandleAsync(Fbl,
            new MemoryStream(microsoft.Sign(SyntheticArf.Redacted(Fbl, message))), Ct));
        Assert.Equal("first@example.org:false:true 1/1", await box.StateAsync());
        Assert.Equal("0:complaint", await box.EventsAsync());
    }

    [Fact]
    public async Task With_the_recipient_hidden_among_several_it_counts_and_suppresses_nobody()
    {
        await using var box = await CreateAsync();
        var message = await box.SendAsync(First, Second);
        var report = box.Signer.Sign(SyntheticArf.Report(Fbl, SyntheticArf.Original(message)));

        Assert.Equal(FeedbackResult.Applied, await box.HandleAsync(report));
        Assert.Equal("1/2", await box.StateAsync());
        Assert.Equal("-:complaint", await box.EventsAsync());
        // The attempt of one of them would be as much a guess as its index.
        Assert.True(await box.Lab.ScalarAsync<bool>(
            "SELECT attempt IS NULL FROM email_events WHERE type = 'email.complained'"));
        Assert.Equal(FeedbackResult.Applied, await box.HandleAsync(report));
        Assert.Equal("1/2", await box.StateAsync());
        Assert.Equal("-:complaint", await box.EventsAsync());
    }

    [Fact]
    public async Task The_recipient_the_report_names_is_the_one_among_several()
    {
        await using var box = await CreateAsync();
        var message = await box.SendAsync(First, Second);

        Assert.Equal(FeedbackResult.Applied, await box.ComplainAsync(message, Second));
        Assert.Equal("second@example.net:false:true 1/2", await box.StateAsync());
        // A forwarded address names nobody of the message.
        Assert.Equal(FeedbackResult.Applied, await box.ComplainAsync(message, "elsewhere@forward.test"));
        Assert.Equal("second@example.net:false:true 2/2", await box.StateAsync());
        // Several names: each that matches.
        const string Third = "third@example.org", Fourth = "fourth@example.org";
        var both = await box.SendAsync(Third, Fourth);
        Assert.Equal(FeedbackResult.Applied, await box.HandleAsync(box.Signer.Sign(SyntheticArf.Report(Fbl,
            SyntheticArf.Original(both), $"Original-Rcpt-To: <{Third}>\nOriginal-Rcpt-To: <{Fourth}>"))));
        Assert.Equal("fourth@example.org:false:true,second@example.net:false:true,third@example.org:false:true 4/4",
            await box.StateAsync());
        Assert.Equal("1:complaint -:complaint", await box.Lab.ScalarAsync<string>($"""
            SELECT string_agg(COALESCE(recipient_index::text, '-') || ':' || reason, ' ' ORDER BY sequence)
            FROM email_events WHERE type = 'email.complained' AND message_id = '{message}'
            """));
    }

    private static async Task<string> PathAsync(Mailbox box, Guid message, int recipient = 1) =>
        ReturnPathAddress.Format(await box.Lab.ScalarAsync<Guid>($"""
            SELECT d.return_path_token FROM email_outbox_recipients r JOIN email_outbox_deliveries d
                ON d.message_id = r.message_id AND d.id = r.delivery_id
            WHERE r.message_id = '{message}' AND r.ordinal = {recipient}
            """), "bounce", "mail.test");

    [Fact]
    public async Task The_return_path_the_report_quotes_correlates_when_the_message_id_is_not_ours()
    {
        await using var box = await CreateAsync();
        var message = await box.SendAsync(First);
        var path = await PathAsync(box, message);
        // Submitted over SMTP with an identifier of the client.
        const string Own = "<own-id@client.test>";

        // The address a report is delivered to is chosen by whoever delivers it: it says nothing.
        Assert.Equal(FeedbackResult.Ignored, await box.HandleAsync(box.Signer.Sign(
            SyntheticArf.Report(Fbl, SyntheticArf.Original(message, messageId: Own))), path));
        Assert.Equal("0/1", await box.StateAsync());
        Assert.Equal(FeedbackResult.Applied, await box.HandleAsync(box.Signer.Sign(
            SyntheticArf.Report(Fbl, SyntheticArf.Original(message, path, messageId: Own))), path));
        Assert.Equal("first@example.org:false:true 1/1", await box.StateAsync());

        var second = await box.SendAsync(Second);
        Assert.Equal(FeedbackResult.Applied, await box.HandleAsync(box.Signer.Sign(SyntheticArf.Named(Fbl,
            SyntheticArf.Original(second, messageId: Own), Second, await PathAsync(box, second)))));
        Assert.Equal("first@example.org:false:true,second@example.net:false:true 2/2", await box.StateAsync());
    }

    [Fact]
    public async Task A_report_says_the_same_to_whatever_address_it_is_sent()
    {
        await using var box = await CreateAsync();
        var message = await box.SendAsync(First);
        var other = await box.SendAsync(Second);
        var report = box.Signer.Sign(SyntheticArf.Named(Fbl, SyntheticArf.Original(message)));

        foreach (var address in new[] { await PathAsync(box, other), await PathAsync(box, message), Fbl })
            Assert.Equal(FeedbackResult.Applied, await box.HandleAsync(report, address));
        Assert.Equal("first@example.org:false:true 1/2", await box.StateAsync());
        Assert.Equal(1L, await box.Lab.ScalarAsync<long>(
            "SELECT count(*) FROM email_events WHERE type = 'email.complained'"));
    }

    [Theory]
    [InlineData("abuse@isp.test")]
    [InlineData("fbl@mx.other.test")]
    [InlineData("fbl@bounce.mail.test")]
    [InlineData("b+0123456789abcdef0123456789abcdef@bounce.mail.test")]
    public async Task A_report_written_to_somebody_else_changes_nothing(string to)
    {
        await using var box = await CreateAsync();
        var message = await box.SendAsync(First);
        // Genuinely signed, about mail somebody wrote with our identifier and then sent on to us.
        var report = box.Signer.Sign(SyntheticArf.Named(to, SyntheticArf.Original(message), "writer@isp.test"));

        Assert.Equal(FeedbackResult.Ignored, await box.HandleAsync(report));
        Assert.Equal("0/1", await box.StateAsync());
        Assert.Null(await box.EventsAsync());
        Assert.Equal(["NotAddressed:arf.mail.yahoo.com"], box.Observed.Answers);
    }

    [Fact]
    public async Task A_report_written_to_an_address_the_operator_lists_counts()
    {
        await using var box = await CreateAsync();
        var message = await box.SendAsync(First);
        var report = box.Signer.Sign(SyntheticArf.Named("Loops <Reports@Operator.test>", SyntheticArf.Original(message)));

        Assert.Equal(FeedbackResult.Ignored, await box.HandleAsync(report));
        await box.Lab.ExecuteAsync("UPDATE email_direct_settings SET feedback_addresses = ARRAY['reports@operator.test']");
        Assert.Equal(FeedbackResult.Applied, await box.HandleAsync(report));
        Assert.Equal("first@example.org:false:true 1/1", await box.StateAsync());
    }

    [Theory]
    [InlineData("From: sender@mail.test, other@elsewhere.test")]
    [InlineData("From: other@elsewhere.test, sender@mail.test")]
    [InlineData("From: sender@mail.test\nFrom: other@elsewhere.test")]
    [InlineData("From: Team: sender@mail.test;")]
    [InlineData("From: <sender@mail.test> <other@elsewhere.test>")]
    public async Task An_author_that_cannot_be_told_apart_changes_nothing(string author)
    {
        await using var box = await CreateAsync();
        var message = await box.SendAsync(First);
        var original = SyntheticArf.Original(message).Replace("From: Sender <sender@mail.test>", author,
            StringComparison.Ordinal);
        Assert.Contains(author, original);

        Assert.Equal(FeedbackResult.Ignored,
            await box.HandleAsync(box.Signer.Sign(SyntheticArf.Named(Fbl, original))));
        Assert.Equal("0/1", await box.StateAsync());
        Assert.Null(await box.EventsAsync());
    }

    [Fact]
    public async Task A_report_naming_one_recipient_suppresses_no_other()
    {
        await using var box = await CreateAsync();
        var message = await box.SendAsync(First, Second);
        // It quotes the return path of the first delivery and names the recipient of the second.
        Assert.Equal(FeedbackResult.Applied, await box.HandleAsync(box.Signer.Sign(SyntheticArf.Named(Fbl,
            SyntheticArf.Original(message, await PathAsync(box, message)), Second))));
        Assert.Equal("second@example.net:false:true 1/2", await box.StateAsync());
    }

    [Fact]
    public async Task A_report_naming_a_recipient_not_yet_sent_to_suppresses_nobody()
    {
        await using var box = await CreateAsync();
        var message = await box.SendAsync(First, Second);
        var report = box.Signer.Sign(SyntheticArf.Named(Fbl, SyntheticArf.Original(message), Second));
        await box.Lab.ExecuteAsync("""
            UPDATE email_outbox_deliveries SET state='pending', completed_at=NULL
                WHERE id = (SELECT delivery_id FROM email_outbox_recipients WHERE ordinal = 2);
            UPDATE email_outbox_recipients SET state='pending' WHERE ordinal = 2
            """);

        Assert.Equal(FeedbackResult.Ignored, await box.HandleAsync(report));
        await box.Lab.ExecuteAsync("""
            UPDATE email_outbox_deliveries SET state='handing_off', lease_id=gen_random_uuid(),
                lease_until=clock_timestamp()+interval '1 minute'
                WHERE id = (SELECT delivery_id FROM email_outbox_recipients WHERE ordinal = 2)
            """);
        Assert.Equal(FeedbackResult.Retry, await box.HandleAsync(report));
        Assert.Equal("0/2", await box.StateAsync());
        Assert.Null(await box.EventsAsync());
    }

    [Fact]
    public async Task Without_a_resolver_a_signed_report_is_asked_for_again()
    {
        await using var box = await CreateAsync();
        var message = await box.SendAsync(First);
        var service = new FeedbackReportService(box.Store, new InternetDeliveryReportReader(), new(box.Store,
            new MimeKitAbuseReportReader(), new MimeKitFeedbackSignatures(null, TimeProvider.System), box.Observed));

        Assert.Equal(FeedbackResult.Retry, await service.HandleAsync(Fbl,
            new MemoryStream(box.Signer.Sign(SyntheticArf.Named(Fbl, SyntheticArf.Original(message)))), Ct));
        Assert.Equal("0/1", await box.StateAsync());
        Assert.Equal(["Deferred:arf.mail.yahoo.com"], box.Observed.Answers);
    }

    [Fact]
    public async Task A_report_that_overtakes_its_delivery_comes_again()
    {
        await using var box = await CreateAsync();
        var message = await box.SendAsync(First);
        await box.Lab.ExecuteAsync("""
            UPDATE email_outbox_deliveries SET state='handing_off', completed_at=NULL, lease_id=gen_random_uuid(),
                lease_until=clock_timestamp()+interval '1 minute';
            UPDATE email_outbox_recipients SET state='pending'
            """);
        Assert.Equal(FeedbackResult.Retry, await box.ComplainAsync(message));
        Assert.Equal("0/1", await box.StateAsync());
    }

    [Fact]
    public async Task A_relay_of_the_organization_and_its_own_domains_suppress_but_do_not_count()
    {
        await using var box = await CreateAsync();
        var message = await box.SendAsync(First);
        await box.Lab.ExecuteAsync($"UPDATE email_outbox_deliveries SET kind=2 WHERE message_id='{message}'");
        Assert.Equal(FeedbackResult.Applied, await box.ComplainAsync(message));
        Assert.Equal("first@example.org:false:true 0/1", await box.StateAsync());

        var own = await box.SendAsync("colleague@mail.test");
        Assert.Equal(FeedbackResult.Applied, await box.ComplainAsync(own, "colleague@mail.test"));
        Assert.Equal("colleague@mail.test:false:true,first@example.org:false:true 0/1", await box.StateAsync());
    }

    [Fact]
    public async Task A_manual_suppression_becomes_one_that_cannot_be_released()
    {
        await using var box = await CreateAsync();
        var message = await box.SendAsync(First);
        var store = new PostgresRecipientSuppressionStore(box.Lab.Database);
        await store.AddAsync(box.Lab.Actor, First, Ct);
        var before = Assert.Single((await store.ListAsync(box.Lab.Actor, null, 50, Ct)).Entries!);
        Assert.Equal((false, true), (before.IsComplaint, before.CanRelease));

        Assert.Equal(FeedbackResult.Applied, await box.ComplainAsync(message));
        var after = Assert.Single((await store.ListAsync(box.Lab.Actor, null, 50, Ct)).Entries!);
        Assert.Equal((true, false, before.ActorId), (after.IsComplaint, after.CanRelease, after.ActorId));
        Assert.NotEqual(before.Revision, after.Revision);
        Assert.Equal(DomainStatus.Conflict,
            await store.ReleaseAsync(box.Lab.Actor, First, after.Revision, "confirmed_error", Ct));
    }

    [Fact]
    public async Task A_full_suppression_list_keeps_the_complaint_until_it_is_moved()
    {
        await using var box = await CreateAsync();
        var message = await box.SendAsync(First);
        await box.Lab.ExecuteAsync($"""
            INSERT INTO email_recipient_suppressions(tenant_id,address,actor_id)
                SELECT '{box.Lab.TenantId}','full-'||i||'@example.org','{box.Lab.AdminId}' FROM generate_series(1,10000) i
            """);
        Assert.Equal(FeedbackResult.Applied, await box.ComplainAsync(message));
        Assert.Equal(1L, await box.Lab.ScalarAsync<long>("SELECT count(*) FROM email_bounce_overflow WHERE complaint"));

        var store = new PostgresRecipientSuppressionStore(box.Lab.Database);
        await box.Lab.ExecuteAsync("DELETE FROM email_recipient_suppressions WHERE address='full-1@example.org'");
        var hold = (await store.ReadHoldAsync(box.Lab.Actor, Ct)).Hold!;
        Assert.True((await store.ReconcileHoldAsync(box.Lab.Actor, hold.Revision, Ct)).Released);
        Assert.True(await box.Lab.ScalarAsync<bool>(
            $"SELECT complaint AND NOT release_allowed FROM email_recipient_suppressions WHERE address='{First}'"));
    }

    private static Task<string> PauseAsync(Mailbox box) => box.Lab.ScalarAsync<string>($"""
        SELECT COALESCE(CASE WHEN paused_at IS NULL THEN 'sending'
            ELSE concat_ws(' ', 'paused', pause_automatic, pause_sample, pause_hard, pause_complaints) END, '')
        FROM email_sending_controls WHERE tenant_id = '{box.Lab.TenantId}'
        """);

    private static string[] Recipients(int count, int from = 0) =>
        Enumerable.Range(from, count).Select(i => $"ok-{i}@example.org").ToArray();

    [Fact]
    public async Task Complaints_pause_sending_from_the_threshold_on()
    {
        await using var box = await CreateAsync(direct: false);
        Assert.Equal("168:5:3", await box.Lab.ScalarAsync<string>("""
            SELECT concat_ws(':', complaint_window_hours, minimum_complaints, complaint_per_mille) FROM email_sending_settings
            """));
        var first = await box.SendAsync(Recipients(20));
        var second = await box.SendAsync(Recipients(20, 20));
        for (var i = 0; i < 4; i++) await box.ComplainAsync(first, $"ok-{i}@example.org");
        Assert.Equal("sending", await PauseAsync(box));
        await box.ComplainAsync(second, "ok-20@example.org");
        Assert.Equal("paused t 40 5", await PauseAsync(box));
        Assert.Equal("complaints:40:5:168", await box.Lab.ScalarAsync<string>("""
            SELECT concat_ws(':', details->>'cause', details->>'answered', details->>'complaints', details->>'windowHours')
            FROM email_sending_events WHERE action = 'paused_automatically'
            """));
        Assert.Equal((box.Lab.TenantId, 40, 0, 5),
            Assert.Single(await box.Lab.Store.AnnounceSendingPausesAsync(TimeSpan.Zero, Ct)));
        // Further complaints are still recorded, without pausing again.
        await box.ComplainAsync(second, "ok-21@example.org");
        Assert.Equal(1L, await box.Lab.ScalarAsync<long>(
            "SELECT count(*) FROM email_sending_events WHERE action = 'paused_automatically'"));

        Assert.Equal(SendingRefusalReason.Paused, (await box.Lab.SubmitAsync("held", First)).Refusal?.Reason);
        var platform = (Tenant: Guid.NewGuid(), Id: Guid.NewGuid());
        await box.Lab.ExecuteAsync($"""
            INSERT INTO tenants(id,name) VALUES ('{platform.Tenant}','Platform');
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version,is_bootstrap)
                VALUES ('{platform.Tenant}','{platform.Id}','admin','unused',false,0,true)
            """);
        Assert.Equal(1, await box.Lab.ScalarAsync<int>($"""
            SELECT rystem_platform_sending_release('{platform.Tenant}','{platform.Id}',0,'{box.Lab.TenantId}',
                (SELECT version FROM email_sending_controls WHERE tenant_id='{box.Lab.TenantId}'),'List cleaned')
            """));
        Assert.Equal("sending", await PauseAsync(box));
        Assert.Equal(0L, await box.Lab.ScalarAsync<long>("SELECT count(*) FROM email_sending_outcomes"));
        // What was answered before the release is not counted again; the complaint still suppresses.
        Assert.Equal(FeedbackResult.Applied, await box.ComplainAsync(first, "ok-10@example.org"));
        Assert.Equal(0L, await box.Lab.ScalarAsync<long>("SELECT count(*) FROM email_sending_outcomes"));
    }

    [Fact]
    public async Task The_rate_is_of_the_recipients_of_the_window()
    {
        await using var box = await CreateAsync(direct: false);
        var message = await box.SendAsync(Recipients(20));
        await box.Lab.ExecuteAsync($"""
            INSERT INTO email_sending_outcomes(tenant_id,hour,sample,hard) VALUES ('{box.Lab.TenantId}',
                date_bin('1 hour', clock_timestamp() - interval '30 hours', timestamptz '2000-01-01'), 1980, 0)
            """);
        for (var i = 0; i < 5; i++) await box.ComplainAsync(message, $"ok-{i}@example.org");
        // 5 of 2000 is 0.25%.
        Assert.Equal("sending", await PauseAsync(box));
        await box.ComplainAsync(message, "ok-5@example.org");
        Assert.Equal("paused t 2000 6", await PauseAsync(box));
    }

    [Fact]
    public async Task Old_answers_and_a_pause_turned_off_do_not_pause()
    {
        await using var box = await CreateAsync(direct: false);
        await box.Lab.ExecuteAsync("""
            UPDATE email_sending_settings SET minimum_complaints=2, complaint_window_hours=48, complaints_since='-infinity'
            """);
        var old = await box.SendAsync(Recipients(10));
        await box.Lab.ExecuteAsync($"""
            UPDATE email_outbox_recipients SET updated_at = clock_timestamp() - interval '50 hours' WHERE message_id='{old}'
            """);
        await box.ComplainAsync(old, "ok-0@example.org");
        await box.ComplainAsync(old, "ok-1@example.org");
        Assert.Equal("sending", await PauseAsync(box));
        Assert.Equal(0L, await box.Lab.ScalarAsync<long>("SELECT COALESCE(sum(complaints),0) FROM email_sending_outcomes"));

        await box.Lab.ExecuteAsync("UPDATE email_sending_settings SET auto_pause=false");
        var recent = await box.SendAsync(Recipients(10, 10));
        await box.ComplainAsync(recent, "ok-10@example.org");
        await box.ComplainAsync(recent, "ok-11@example.org");
        Assert.Equal("sending", await PauseAsync(box));
        Assert.Equal(2L, await box.Lab.ScalarAsync<long>("SELECT sum(complaints) FROM email_sending_outcomes"));
        // Another complaint after it is turned on again evaluates what is counted.
        await box.Lab.ExecuteAsync("UPDATE email_sending_settings SET auto_pause=true");
        await box.ComplainAsync(recent, "ok-12@example.org");
        Assert.Equal("paused t 20 3", await PauseAsync(box));
    }
}
