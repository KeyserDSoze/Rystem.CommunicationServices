using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Limits;

/// <summary>The pause for abuse, from real delivery outcomes (015-AC-09 to AC-15).</summary>
[Collection("DKIM signing")]
public sealed class SendingPauseTests : PostgresHostFixture
{
    private static CancellationToken Ct => CancellationToken.None;
    private int messages;

    private async Task<DeliveryLab> LabAsync(int minimumSample = 20, int minimumHard = 5, int percent = 10)
    {
        var lab = await DeliveryLab.CreateAsync(ScopedConnection, schema);
        await lab.ExecuteAsync($"""
            UPDATE email_sending_controls SET standard=true WHERE tenant_id='{lab.TenantId}';
            UPDATE email_sending_settings SET minimum_sample={minimumSample}, minimum_hard={minimumHard},
                hard_percent={percent}
            """);
        return lab;
    }

    /// <summary>Addresses that the scripted receiving side answers by their first word.</summary>
    private static string[] Recipients(string answer, int count, string domain = "example.org", int from = 0) =>
        Enumerable.Range(from, count).Select(i => $"{answer}-{i}@{domain}").ToArray();

    private async Task<Guid> EnqueueAsync(DeliveryLab lab, string[] recipients) =>
        await lab.EnqueueAsync("m" + ++messages, recipients);

    private async Task SendAsync(DeliveryLab lab, params string[] recipients)
    {
        var service = lab.Service(new Answering());
        foreach (var chunk in recipients.Chunk(20))
        {
            await EnqueueAsync(lab, chunk);
            Assert.NotEqual(DispatchCycleResult.Idle, await service.RunOnceAsync(Ct));
        }
    }

    private static Task<bool> PausedAsync(DeliveryLab lab) => lab.ScalarAsync<bool>(
        $"SELECT paused_at IS NOT NULL FROM email_sending_controls WHERE tenant_id='{lab.TenantId}'");

    private static Task<string> CountedAsync(DeliveryLab lab) => lab.ScalarAsync<string>($"""
        SELECT COALESCE(sum(hard),0)||'/'||COALESCE(sum(sample),0) FROM email_sending_outcomes WHERE tenant_id='{lab.TenantId}'
        """);

    private static Task<long> EventsAsync(DeliveryLab lab, string action) => lab.ScalarAsync<long>(
        $"SELECT count(*) FROM email_sending_events WHERE tenant_id='{lab.TenantId}' AND action='{action}'");

    private sealed record Operator(Guid Tenant, Guid Id);

    private static async Task<Operator> OperatorAsync(DeliveryLab lab)
    {
        var platform = new Operator(Guid.NewGuid(), Guid.NewGuid());
        await lab.ExecuteAsync($"""
            INSERT INTO tenants(id,name) VALUES ('{platform.Tenant}','Platform');
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version,is_bootstrap)
                VALUES ('{platform.Tenant}','{platform.Id}','admin','unused',false,0,true)
            """);
        return platform;
    }

    private static async Task<int> ReleaseAsync(DeliveryLab lab, Operator platform, string reason = "List cleaned") =>
        await lab.ScalarAsync<int>($"""
            SELECT rystem_platform_sending_release('{platform.Tenant}','{platform.Id}',0,'{lab.TenantId}',
                (SELECT version FROM email_sending_controls WHERE tenant_id='{lab.TenantId}'),'{reason}')
            """);

    [Fact]
    public async Task Unknown_mailboxes_pause_sending_once_enough_recipients_were_answered()
    {
        await using var lab = await LabAsync();
        await SendAsync(lab, [.. Recipients("gone", 5), .. Recipients("ok", 14)]);
        Assert.False(await PausedAsync(lab));
        Assert.Equal("5/19", await CountedAsync(lab));

        await SendAsync(lab, Recipients("ok", 1, from: 14));

        Assert.True(await PausedAsync(lab));
        Assert.Equal("t|t|20|5", await lab.ScalarAsync<string>($"""
            SELECT concat_ws('|',pause_automatic,NOT announced,pause_sample,pause_hard) FROM email_sending_controls
            WHERE tenant_id='{lab.TenantId}'
            """));
        Assert.Equal(1L, await EventsAsync(lab, "paused_automatically"));
        var refused = await lab.SubmitAsync("after", "someone@example.org");
        Assert.Equal(SendingRefusalReason.Paused, refused.Refusal?.Reason);
    }

    [Theory]
    [InlineData("gone", true)]
    [InlineData("disabled", true)]
    [InlineData("policy", false)]
    [InlineData("nodomain", false)]
    [InlineData("nullmx", false)]
    [InlineData("content", false)]
    [InlineData("plain", false)]
    [InlineData("relayblocked", false)]
    [InlineData("later", false)]
    [InlineData("lost", false)]
    public async Task Only_answers_about_a_mailbox_count(string answer, bool counts)
    {
        await using var lab = await LabAsync();

        await SendAsync(lab, [.. Recipients("ok", 15), .. Recipients(answer, 5)]);

        Assert.Equal(counts ? "5/20" : "0/15", await CountedAsync(lab));
        Assert.Equal(counts, await PausedAsync(lab));
    }

    [Theory]
    [InlineData(19, 19, false)] // Every one of them, but fewer than the smallest sample.
    [InlineData(5, 60, false)]  // 8.3 per cent.
    [InlineData(6, 60, true)]   // 10 per cent exactly.
    [InlineData(4, 40, false)]  // 10 per cent, but fewer failures than the smallest number.
    public async Task A_pause_needs_the_sample_the_number_of_failures_and_the_share(int gone, int all, bool paused)
    {
        await using var lab = await LabAsync();

        await SendAsync(lab, [.. Recipients("ok", all - gone), .. Recipients("gone", gone)]);

        Assert.Equal($"{gone}/{all}", await CountedAsync(lab));
        Assert.Equal(paused, await PausedAsync(lab));
    }

    [Fact]
    public async Task Mail_to_the_organizations_own_domains_does_not_dilute_the_share()
    {
        await using var lab = await LabAsync();

        await SendAsync(lab, Recipients("ok", 100, "mail.test"));
        Assert.Equal("0/0", await CountedAsync(lab));
        await SendAsync(lab, [.. Recipients("ok", 15), .. Recipients("gone", 5)]);

        Assert.True(await PausedAsync(lab));
    }

    [Fact]
    public async Task Answers_older_than_the_window_are_not_counted()
    {
        await using var lab = await LabAsync();
        await lab.ExecuteAsync($"""
            INSERT INTO email_sending_outcomes(tenant_id,hour,sample,hard)
                VALUES ('{lab.TenantId}',date_trunc('hour',clock_timestamp()-interval '25 hours'),100,50)
            """);

        await SendAsync(lab, Recipients("ok", 20));

        Assert.False(await PausedAsync(lab));
    }

    [Fact]
    public async Task The_automatic_pause_can_be_switched_off()
    {
        await using var lab = await LabAsync();
        await lab.ExecuteAsync("UPDATE email_sending_settings SET auto_pause=false");

        await SendAsync(lab, Recipients("gone", 20));

        Assert.False(await PausedAsync(lab));
        Assert.Equal("20/20", await CountedAsync(lab));
    }

    [Fact]
    public async Task Queued_mail_of_a_paused_organization_is_held_and_leaves_after_the_release()
    {
        await using var lab = await LabAsync();
        var platform = await OperatorAsync(lab);
        await lab.ExecuteAsync($"UPDATE email_sending_settings SET minimum_sample=20");
        await EnqueueAsync(lab, Recipients("gone", 20));
        var held = await EnqueueAsync(lab, ["ok-held@example.org"]);
        var transport = new Answering();
        var service = lab.Service(transport);
        await service.RunOnceAsync(Ct);
        Assert.True(await PausedAsync(lab));

        Assert.Equal(DispatchCycleResult.Idle, await service.RunOnceAsync(Ct));
        // What a later attempt made due again is held too, and is no work for an autoscaler.
        await lab.ExecuteAsync($"UPDATE email_outbox_deliveries SET next_attempt_at=clock_timestamp() WHERE message_id='{held}'");
        Assert.Equal(DispatchCycleResult.Idle, await service.RunOnceAsync(Ct));
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT rystem_delivery_backlog(ARRAY[1,2,3])"));
        Assert.Equal(1, transport.Sessions);
        Assert.Equal("pending", (await lab.MessageAsync(held)).State);

        Assert.Equal(1, await ReleaseAsync(lab, platform));

        Assert.Equal(DispatchCycleResult.AcceptedRecorded, await service.RunOnceAsync(Ct));
        Assert.Equal("sent", (await lab.MessageAsync(held)).State);
        Assert.Equal(1L, await EventsAsync(lab, "released"));
    }

    [Fact]
    public async Task After_a_release_the_figures_that_caused_the_pause_are_not_counted_again()
    {
        await using var lab = await LabAsync();
        var platform = await OperatorAsync(lab);
        await SendAsync(lab, [.. Recipients("ok", 15), .. Recipients("gone", 5)]);
        var earlier = await lab.ScalarAsync<Guid>("SELECT id FROM email_outbox ORDER BY created_at LIMIT 1");
        Assert.Equal(1, await ReleaseAsync(lab, platform));
        Assert.Equal("0/0", await CountedAsync(lab));

        // A report about a message answered before the release arrives after it.
        Assert.InRange(await lab.ScalarAsync<int>(
            $"SELECT rystem_api_key_bounce_record('{lab.TenantId}','{earlier}','ok-0@example.org',2)"), 1, 3);
        await SendAsync(lab, [.. Recipients("ok", 20, from: 100), .. Recipients("gone", 2, from: 100)]);

        Assert.False(await PausedAsync(lab));
        Assert.Equal("2/22", await CountedAsync(lab));
    }

    [Fact]
    public async Task A_later_report_of_an_unknown_mailbox_counts_once_for_its_recipient()
    {
        await using var lab = await LabAsync();
        await SendAsync(lab, [.. Recipients("ok", 18), .. Recipients("lost", 2)]);
        var message = await lab.ScalarAsync<Guid>("SELECT id FROM email_outbox LIMIT 1");
        Assert.Equal("0/18", await CountedAsync(lab));
        async Task Report(string address, int kind) => await lab.ScalarAsync<int>(
            $"SELECT rystem_api_key_bounce_record('{lab.TenantId}','{message}','{address}',{kind})");

        await Report("ok-0@example.org", 1); // Delayed: nothing.
        Assert.Equal("0/18", await CountedAsync(lab));
        foreach (var i in Enumerable.Range(0, 3)) await Report($"ok-{i}@example.org", 2);
        await Report("ok-0@example.org", 2);
        Assert.Equal("3/18", await CountedAsync(lab));
        Assert.False(await PausedAsync(lab));
        // A handoff whose end nobody saw is answered by its report.
        await Report("lost-0@example.org", 2);
        await Report("lost-1@example.org", 2);

        Assert.Equal("5/20", await CountedAsync(lab));
        Assert.True(await PausedAsync(lab));
    }

    [Fact]
    public async Task A_delivery_report_to_the_return_path_counts_an_unknown_mailbox_and_no_other_bounce()
    {
        await using var lab = await DirectLab.CreateAsync(ScopedConnection, schema);
        await using var store = new PostgresReturnPathStore(await lab.Lab.RoleAsync(
            "rystem_feedback_accepts(text), rystem_feedback_record(uuid,text,text,boolean,integer)"));
        await store.ValidateAsync(Ct);
        var reports = new FeedbackReportService(store, new InternetDeliveryReportReader());
        async Task Report(string recipient, string status)
        {
            var message = await lab.Lab.EnqueueAsync(recipient[..recipient.IndexOf('@')], recipient);
            await lab.Service(new ScriptedTransport()).RunOnceAsync(Ct);
            var address = ReturnPathAddress.Format(await lab.Lab.ScalarAsync<Guid>(
                $"SELECT return_path_token FROM email_outbox_deliveries WHERE message_id='{message}'"), "bounce", "mail.test");
            var report = SyntheticDsn.Postfix(address, SyntheticDsn.Group(recipient, "failed", status));
            Assert.Equal(FeedbackResult.Applied, await reports.HandleAsync(address, new MemoryStream(report), Ct));
            Assert.Equal(FeedbackResult.Applied, await reports.HandleAsync(address, new MemoryStream(report), Ct));
        }

        await Report("full@example.org", "5.2.2");
        await Report("gone@example.org", "5.1.1");

        Assert.Equal("1/2", await CountedAsync(lab.Lab));
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(4, 2)]
    [InlineData(5, 3)]
    public async Task Reports_about_a_message_to_several_recipients_count_up_to_half_of_them(int recipients, int counted)
    {
        await using var lab = await LabAsync();
        var sent = Recipients("ok", recipients);
        await SendAsync(lab, sent);
        // Through an aligned relay one return path serves them all, so any of them could write about the others.
        var token = await lab.ScalarAsync<Guid>(
            "UPDATE email_outbox_deliveries SET return_path_aligned=true RETURNING return_path_token");

        foreach (var address in sent)
            await lab.ScalarAsync<int>($"SELECT rystem_feedback_record('{token}','bounce.mail.test','{address}',false,3)");

        Assert.Equal($"{counted}/{recipients}", await CountedAsync(lab));
        Assert.Equal(0L, await lab.ScalarAsync<long>("SELECT count(*) FROM email_recipient_suppressions"));
    }

    [Fact]
    public async Task What_the_organizations_own_relay_answers_counts_neither_way()
    {
        await using var lab = await LabAsync();
        await lab.SaveTenantRelayAsync(587);
        await SendAsync(lab, [.. Recipients("ok", 20), .. Recipients("gone", 20)]);
        var message = await lab.ScalarAsync<Guid>(
            "SELECT message_id FROM email_outbox_recipients WHERE state='accepted' LIMIT 1");

        await lab.ScalarAsync<int>($"SELECT rystem_api_key_bounce_record('{lab.TenantId}','{message}','ok-0@example.org',2)");

        Assert.Equal(2L, await lab.ScalarAsync<long>("SELECT count(*) FROM email_outbox_deliveries WHERE kind=2"));
        Assert.Equal("0/0", await CountedAsync(lab));
        Assert.False(await PausedAsync(lab));
    }

    [Fact]
    public async Task A_message_already_taken_for_delivery_is_not_handed_over_once_sending_is_paused()
    {
        await using var lab = await LabAsync();
        await EnqueueAsync(lab, Recipients("ok", 1));
        var transport = new ScriptedTransport
        {
            BeforeFence = () => lab.ExecuteAsync($"""
                UPDATE email_sending_controls SET paused_at=clock_timestamp(), pause_automatic=false, pause_reason='x'
                    WHERE tenant_id='{lab.TenantId}'
                """)
        };

        await lab.Service(transport).RunOnceAsync(Ct);

        Assert.Empty(transport.Grants);
        Assert.Equal("deferred", await lab.ScalarAsync<string>("SELECT state FROM email_outbox_recipients"));
    }

    [Fact]
    public async Task Outcomes_recorded_at_the_same_time_pause_once()
    {
        await using var lab = await LabAsync();
        await SendAsync(lab, Recipients("ok", 40));
        var sent = new List<(Guid Message, string Address)>();
        await using (var command = lab.Source.CreateCommand("SELECT id, unnest(recipients) FROM email_outbox"))
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync()) sent.Add((reader.GetGuid(0), reader.GetString(1)));

        await Task.WhenAll(sent.Take(12).Select(x => Task.Run(() => lab.ScalarAsync<int>(
            $"SELECT rystem_api_key_bounce_record('{lab.TenantId}','{x.Message}','{x.Address}',2)"))));

        Assert.True(await PausedAsync(lab));
        Assert.Equal(1L, await EventsAsync(lab, "paused_automatically"));
        Assert.Equal("12/40", await CountedAsync(lab));
    }

    [Fact]
    public async Task Each_automatic_pause_is_announced_to_one_delivery_host_once()
    {
        await using var lab = await LabAsync();
        await SendAsync(lab, Recipients("gone", 20));
        const string announce = "SELECT COALESCE(string_agg(concat_ws(':',tenant_id,sample,hard),','),'') FROM rystem_delivery_sending_announce(0)";

        Assert.Equal($"{lab.TenantId}:20:20", await lab.ScalarAsync<string>(announce));
        Assert.Equal("", await lab.ScalarAsync<string>(announce));
    }

    /// <summary>Answers each recipient by the first word of its address.</summary>
    private sealed class Answering : IDeliveryTransport
    {
        public int Sessions { get; private set; }

        public async Task<DeliveryResult> DeliverAsync(DeliveryRequest request,
            Func<CancellationToken, Task<HandoffGrant?>> beginHandoff, CancellationToken ct)
        {
            var grant = await beginHandoff(ct);
            if (grant is null) return new(false, [], "not_started");
            Sessions++;
            return new(true, grant.Recipients.Select(Answer).ToArray(), null);
        }

        private static RecipientOutcome Answer(string address) => address[..address.IndexOf('-')] switch
        {
            "gone" => new(address, RecipientState.Rejected, 550, "5.1.1"),
            "disabled" => new(address, RecipientState.Rejected, 550, "5.2.1"),
            "policy" => new(address, RecipientState.Rejected, 550, "5.7.1"),
            "nodomain" => new(address, RecipientState.Rejected, 550, "5.1.2"),
            "nullmx" => new(address, RecipientState.Rejected, 556, "5.1.10"),
            "content" => new(address, RecipientState.Rejected, 554, "5.6.0"),
            "plain" => new(address, RecipientState.Rejected, 550),
            // 5.4.1 is an answer about a mailbox only from the recipient's own server.
            "relayblocked" => new(address, RecipientState.Rejected, 550, "5.4.1"),
            "later" => new(address, RecipientState.Deferred, 451, "4.3.0"),
            "lost" => new(address, RecipientState.Uncertain),
            _ => new(address, RecipientState.Accepted, 250, "2.0.0")
        };
    }
}
