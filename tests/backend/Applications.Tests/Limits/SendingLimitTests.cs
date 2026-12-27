using System.Net;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Business.Mail.Inbound;
using Rystem.CommunicationServices.Business.Mail.Submission;
using Rystem.CommunicationServices.Business.Templates;
using Rystem.CommunicationServices.Domains;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Domains.Mail.Authentication;
using Rystem.CommunicationServices.Domains.Templates;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Rystem.CommunicationServices.Infrastructures.Templates;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Limits;

/// <summary>The allowance in recipients, on every way of accepting a message (015-AC-01 to AC-07).</summary>
[Collection("DKIM signing")]
public sealed class SendingLimitTests : PostgresHostFixture
{
    private static CancellationToken Ct => CancellationToken.None;

    private Task<DeliveryLab> LabAsync() => DeliveryLab.CreateAsync(ScopedConnection, schema);

    private static string[] To(params int[] numbers) => numbers.Select(x => $"r{x}@example.org").ToArray();

    internal static Task LimitsAsync(DeliveryLab lab, int perHour, int perDay, int perMessage = 20) => lab.ExecuteAsync($"""
        UPDATE email_sending_controls SET per_hour={perHour}, per_day={perDay} WHERE tenant_id='{lab.TenantId}';
        UPDATE email_sending_settings SET per_message={perMessage}
        """);

    private static Task<long> UsedAsync(DeliveryLab lab) => lab.ScalarAsync<long>(
        $"SELECT COALESCE(sum(recipients),0) FROM email_sending_usage WHERE tenant_id='{lab.TenantId}'");

    private static Task<long> StoredAsync(DeliveryLab lab) => lab.ScalarAsync<long>("SELECT count(*) FROM email_outbox");

    private static Task PauseAsync(DeliveryLab lab) => lab.ExecuteAsync($"""
        UPDATE email_sending_controls SET paused_at=clock_timestamp(), pause_automatic=false, pause_reason='Synthetic'
        WHERE tenant_id='{lab.TenantId}'
        """);

    private static SendingRefusal Refused(OutboxEnqueueResult result)
    {
        Assert.Equal(OutboxEnqueueStatus.SendingRefused, result.Status);
        Assert.Null(result.MessageId);
        return result.Refusal!;
    }

    [Fact]
    public async Task A_message_that_does_not_fit_the_hour_or_the_day_is_refused_whole_and_counts_nothing()
    {
        await using var lab = await LabAsync();
        await LimitsAsync(lab, 5, 8);
        await lab.EnqueueAsync("a", To(1, 2, 3));

        var hour = Refused(await lab.SubmitAsync("b", To(4, 5, 6)));

        Assert.Equal((SendingRefusalReason.Limit, "hour", 5), (hour.Reason, hour.Window, hour.Limit));
        Assert.InRange(hour.RetryAfterSeconds, 3590, 3660);
        Assert.Equal((1L, 3L), (await StoredAsync(lab), await UsedAsync(lab)));
        // Exactly the allowance fits.
        await lab.EnqueueAsync("c", To(4, 5));

        await lab.ExecuteAsync("UPDATE email_sending_usage SET minute=minute-interval '61 minutes'");
        await lab.EnqueueAsync("d", To(6, 7, 8));
        var day = Refused(await lab.SubmitAsync("e", To(9)));

        Assert.Equal((SendingRefusalReason.Limit, "day", 8), (day.Reason, day.Window, day.Limit));
        Assert.InRange(day.RetryAfterSeconds, 82_600, 82_800);
        Assert.Equal((3L, 8L), (await StoredAsync(lab), await UsedAsync(lab)));
    }

    [Fact]
    public async Task Retry_after_is_when_enough_of_the_oldest_recipients_have_left_the_window()
    {
        await using var lab = await LabAsync();
        await LimitsAsync(lab, 5, 1000);
        await lab.ExecuteAsync($"""
            INSERT INTO email_sending_usage(tenant_id,minute,recipients) VALUES
                ('{lab.TenantId}',date_trunc('minute',clock_timestamp()-interval '50 minutes'),3),
                ('{lab.TenantId}',date_trunc('minute',clock_timestamp()-interval '10 minutes'),2)
            """);

        Assert.InRange(Refused(await lab.SubmitAsync("two", To(1, 2))).RetryAfterSeconds, 595, 660);
        Assert.InRange(Refused(await lab.SubmitAsync("four", To(1, 2, 3, 4))).RetryAfterSeconds, 2995, 3060);
        // What has left the window is no longer counted.
        await lab.ExecuteAsync("UPDATE email_sending_usage SET minute=minute-interval '12 minutes' WHERE recipients=3");
        await lab.EnqueueAsync("three", To(1, 2, 3));
    }

    [Fact]
    public async Task A_message_with_more_recipients_than_one_may_have_is_refused_as_such()
    {
        await using var lab = await LabAsync();
        await LimitsAsync(lab, 1000, 1000, perMessage: 2);

        var refused = Refused(await lab.SubmitAsync("a", To(1, 2, 3)));

        Assert.Equal((SendingRefusalReason.TooManyRecipients, 2), (refused.Reason, refused.Limit));
        // Larger than a whole hour: waiting would not help, so it is not a matter of time.
        await LimitsAsync(lab, 2, 1000);
        refused = Refused(await lab.SubmitAsync("b", To(1, 2, 3)));
        Assert.Equal((SendingRefusalReason.TooManyRecipients, 2), (refused.Reason, refused.Limit));
        Assert.Equal(0L, await UsedAsync(lab));
    }

    [Fact]
    public async Task A_repeated_request_is_answered_as_before_when_nothing_more_may_be_sent()
    {
        await using var lab = await LabAsync();
        await LimitsAsync(lab, 1, 1);
        var first = await lab.EnqueueAsync("a", To(1));

        var again = await lab.SubmitAsync("a", To(1));

        Assert.Equal((OutboxEnqueueStatus.Duplicate, first), (again.Status, again.MessageId!.Value));
        Assert.Equal(1L, await UsedAsync(lab));
        await PauseAsync(lab);
        Assert.Equal(OutboxEnqueueStatus.Duplicate, (await lab.SubmitAsync("a", To(1))).Status);
        Assert.Equal(SendingRefusalReason.Paused, Refused(await lab.SubmitAsync("b", To(1))).Reason);
        Assert.Equal(1L, await StoredAsync(lab));
    }

    [Fact]
    public async Task Concurrent_acceptances_never_exceed_the_allowance()
    {
        await using var lab = await LabAsync();
        await LimitsAsync(lab, 10, 1000);

        var results = await Task.WhenAll(Enumerable.Range(0, 30).Select(i => Task.Run(() => lab.SubmitAsync("p" + i, To(i)))));

        Assert.Equal(10, results.Count(x => x.Status == OutboxEnqueueStatus.Enqueued));
        Assert.Equal(20, results.Count(x => x.Status == OutboxEnqueueStatus.SendingRefused));
        Assert.Equal((10L, 10L), (await StoredAsync(lab), await UsedAsync(lab)));
    }

    [Fact]
    public async Task A_new_organization_starts_small_and_the_standard_level_raises_it()
    {
        await using var lab = await LabAsync();
        await lab.ExecuteAsync("""
            UPDATE email_sending_settings SET starting_per_hour=2, starting_per_day=2, standard_per_hour=4, standard_per_day=4
            """);
        await lab.EnqueueAsync("a", To(1, 2));
        Assert.Equal(2, Refused(await lab.SubmitAsync("b", To(3))).Limit);

        await lab.ExecuteAsync($"UPDATE email_sending_controls SET standard=true WHERE tenant_id='{lab.TenantId}'");

        await lab.EnqueueAsync("c", To(3, 4));
        Assert.Equal(4, Refused(await lab.SubmitAsync("d", To(5))).Limit);
    }

    [Fact]
    public async Task The_platforms_own_organization_is_standard_and_others_are_not()
    {
        await using var lab = await LabAsync();
        var (platform, other) = (Guid.NewGuid(), Guid.NewGuid());
        await lab.ExecuteAsync($"""
            INSERT INTO tenants(id,name) VALUES ('{platform}','Platform'),('{other}','Customer');
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version,is_bootstrap)
                VALUES ('{platform}','{Guid.NewGuid()}','admin','unused',false,0,true);
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
                VALUES ('{other}','{Guid.NewGuid()}','customer','unused',false,0);
            """);

        Assert.True(await lab.ScalarAsync<bool>($"SELECT standard FROM email_sending_controls WHERE tenant_id='{platform}'"));
        Assert.False(await lab.ScalarAsync<bool>($"SELECT standard FROM email_sending_controls WHERE tenant_id='{other}'"));
    }

    [Fact]
    public async Task A_portal_test_counts_against_the_allowance_and_a_paused_organization_sends_none()
    {
        await using var lab = await LabAsync();
        await LimitsAsync(lab, 1, 1);
        var service = new PortalTestSendService(new PostgresMessageQueryStore(lab.Database),
            new DomainAdmissionPolicy(allowTestDomains: true), TimeProvider.System);
        Assert.Equal(TestSendStatus.Enqueued, (await service.SendAsync(lab.Actor, lab.SenderId, "owner@example.org", Ct)).Status);

        var refused = await service.SendAsync(lab.Actor, lab.SenderId, "owner@example.org", Ct);

        Assert.Equal((TestSendStatus.SendingRefused, SendingRefusalReason.Limit), (refused.Status, refused.Refusal?.Reason));
        await PauseAsync(lab);
        refused = await service.SendAsync(lab.Actor, lab.SenderId, "owner@example.org", Ct);
        Assert.Equal((TestSendStatus.SendingRefused, SendingRefusalReason.Paused), (refused.Status, refused.Refusal?.Reason));
        Assert.Equal((1L, 1L), (await StoredAsync(lab), await UsedAsync(lab)));
        // The refused attempts do not use up the tests of the hour.
        Assert.Equal(1L, await lab.ScalarAsync<long>("SELECT count(*) FROM email_transport_audit WHERE action='message.test_sent'"));
    }

    [Fact]
    public async Task A_template_test_obeys_the_same_allowance()
    {
        await using var lab = await LabAsync();
        await LimitsAsync(lab, 1, 1);
        var templates = new TemplateService(new PostgresTemplateStore(lab.Database),
            new TemplateCompiler(new MimeKitTemplateHtmlInspector()));
        var id = (await templates.CreateAsync(lab.Actor, "Welcome", Ct)).Template!.Summary.Id;
        var draft = (await templates.CreateDraftAsync(lab.Actor, id, 0, null, Ct)).Template!;
        await templates.SaveDraftAsync(lab.Actor, id, draft.Versions[0].Revision, new("Welcome", "<p>Hello</p>", null), null, Ct);
        var tests = new TemplateTestSendService(templates, new PostgresMessageQueryStore(lab.Database),
            new PostgresTemplateTestSendStore(lab.Database), new DomainAdmissionPolicy(allowTestDomains: true));
        Task<TemplateTestResult> SendAsync() => tests.SendAsync(lab.Actor, id, 1, lab.SenderId, "owner@example.org",
            TemplateVariables.TryCreate(TemplateValue.Object([]))!, Guid.NewGuid(), Ct);
        Assert.Equal(TemplateTestStatus.Enqueued, (await SendAsync()).Status);

        var refused = await SendAsync();

        Assert.Equal((TemplateTestStatus.SendingRefused, SendingRefusalReason.Limit), (refused.Status, refused.Refusal?.Reason));
        Assert.Equal(1L, await StoredAsync(lab));
    }

    [Fact]
    public async Task Mailbox_submission_obeys_the_same_allowance()
    {
        await using var lab = await SubmissionLab.CreateAsync(ScopedConnection, schema);
        await LimitsAsync(lab.Delivery, 3, 1000);

        Assert.Equal(SubmissionStatus.TooManyRecipients, (await lab.SubmitAsync(null, To(1, 2, 3, 4))).Status);
        await lab.EnqueueAsync(null, To(1, 2));
        // One recipient is left: the message of two passes the check at the door and is refused when it is queued.
        Assert.Equal(SubmissionStatus.SendingLimit, (await lab.SubmitAsync(null, To(3, 4))).Status);
        await lab.EnqueueAsync(null, To(3));
        Assert.Equal(SubmissionStatus.SendingLimit, (await lab.SubmitAsync(null, To(4))).Status);
        await PauseAsync(lab.Delivery);
        Assert.Equal(SubmissionStatus.SendingPaused, (await lab.SubmitAsync(null, To(4))).Status);
        Assert.Equal((2L, 3L), (await StoredAsync(lab.Delivery), await UsedAsync(lab.Delivery)));
    }

    [Fact]
    public async Task A_message_that_no_longer_fits_is_refused_before_it_is_scanned_or_stored()
    {
        await using var lab = await SubmissionLab.CreateAsync(ScopedConnection, schema);
        await LimitsAsync(lab.Delivery, 3, 1000);
        await lab.EnqueueAsync(null, To(1, 2));
        await lab.Mail.ExecuteAsync($"UPDATE mail_settings SET malware_scan=1 WHERE tenant_id='{lab.Tenant}'");
        var scans = lab.Scanner.Scans;
        var stored = await lab.Delivery.ScalarAsync<long>("SELECT count(*) FROM mail_content");

        var outcome = await lab.SubmitAsync(null, To(3, 4));

        Assert.Equal(SubmissionStatus.SendingLimit, outcome.Status);
        Assert.Equal((scans, stored), (lab.Scanner.Scans, await lab.Delivery.ScalarAsync<long>("SELECT count(*) FROM mail_content")));
    }

    [Fact]
    public async Task The_submission_server_answers_a_temporary_code_and_takes_nothing()
    {
        await using var lab = await SubmissionLab.CreateAsync(ScopedConnection, schema);
        await LimitsAsync(lab.Delivery, 3, 1000);
        await lab.EnqueueAsync(null, To(1, 2));
        using var processing = new SemaphoreSlim(1);
        var handler = new SubmissionMailHandler(lab.Identity, new SignedIn(), lab.Service(), processing);
        Task<InboundStart> Begin() => handler.BeginAsync(
            new InboundEnvelope("session", IPAddress.Loopback, "client.test", true, SubmissionLab.Address), Ct);

        // Every recipient is taken and the whole message refused: no part of it goes out.
        var transaction = (await Begin()).Transaction!;
        Assert.Equal(250, (await transaction.AddRecipientAsync("r3@example.org", Ct)).Code);
        Assert.Equal(250, (await transaction.AddRecipientAsync("r4@example.org", Ct)).Code);
        var refused = await transaction.AcceptAsync(new MemoryStream(SubmissionLab.Message()), Ct);
        Assert.Equal((451, "4.7.1"), (refused.Code, refused.Enhanced));
        Assert.Equal(1L, await StoredAsync(lab.Delivery));

        await LimitsAsync(lab.Delivery, 100, 1000, perMessage: 1);
        transaction = (await Begin()).Transaction!;
        Assert.Equal(250, (await transaction.AddRecipientAsync("r3@example.org", Ct)).Code);
        var tooMany = await transaction.AddRecipientAsync("r4@example.org", Ct);
        Assert.Equal((452, "4.5.3"), (tooMany.Code, tooMany.Enhanced));

        await LimitsAsync(lab.Delivery, 2, 1000);
        var full = (await Begin()).Reply;
        Assert.Equal((451, "4.7.1"), (full.Code, full.Enhanced));
        await LimitsAsync(lab.Delivery, 100, 1000);
        await PauseAsync(lab.Delivery);
        var paused = (await Begin()).Reply;
        Assert.Equal((451, "4.7.1"), (paused.Code, paused.Enhanced));
        Assert.Contains("paused", paused.Lines[0], StringComparison.OrdinalIgnoreCase);
    }

    private sealed class SignedIn : IMailAuthenticator
    {
        public Task<MailAuthResult> AuthenticateAsync(string user, string secret, MailScopes scope, IPAddress source,
            CancellationToken ct) => throw new NotSupportedException();
        public Task<MailAuthResult> AuthenticateTokenAsync(string user, string token, MailScopes scope, IPAddress source,
            CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> IsCurrentAsync(MailIdentity identity, MailScopes scope, CancellationToken ct) => Task.FromResult(true);
    }
}
