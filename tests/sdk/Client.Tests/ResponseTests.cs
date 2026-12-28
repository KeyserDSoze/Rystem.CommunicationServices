using System.Net;
using Xunit;

namespace Rystem.CommunicationServices.Client.Tests;

public sealed class ResponseTests
{
    private static readonly Guid Id = Guid.Parse("33333333-3333-4333-8333-333333333333");

    private static string Status(string state = "accepted_by_transport", string failure = "null", string transport = "\"direct\"",
        string recipient = "bounced", string reason = "\"mailbox_unknown\"") => $$"""
        {"messageId":"{{Id}}","state":"{{state}}","attemptCount":2,"createdAt":"2026-12-28T10:00:00.5+00:00",
         "completedAt":"2026-12-28T10:01:00+00:00","failure":{{failure}},"temporaryBounces":1,"hardBounces":1,"transport":{{transport}},
         "added":{"later":true},
         "recipients":[{"index":0,"state":"{{recipient}}","attemptCount":1,"smtpCode":550,"enhancedStatus":"5.1.1",
           "reason":{{reason}},"updatedAt":"2026-12-28T10:00:59+00:00","added":1},
          {"index":1,"state":"pending","attemptCount":0,"smtpCode":null,"enhancedStatus":null,"reason":null,
           "updatedAt":"2026-12-28T10:00:00+00:00"}]}
        """;

    private static async Task<MessageStatus> Read(string json) =>
        await new FakeServer().Then(HttpStatusCode.OK, json).Client().GetStatusAsync(Id);

    [Fact]
    public async Task A_receipt_has_the_message_and_whether_it_was_a_duplicate()
    {
        var server = new FakeServer().Accepted(Id, duplicate: true);
        var receipt = await server.Client().SendAsync(FakeServer.Message());
        Assert.Equal((Id, true, null), (receipt.MessageId, receipt.Duplicate, receipt.TemplateVersion));
    }

    [Fact]
    public async Task A_status_is_typed()
    {
        var status = await Read(Status());
        Assert.Equal((Id, MessageState.AcceptedByTransport, "accepted_by_transport", 2),
            (status.MessageId, status.State, status.RawState, status.AttemptCount));
        Assert.Equal(DateTimeOffset.Parse("2026-12-28T10:00:00.5+00:00", System.Globalization.CultureInfo.InvariantCulture), status.CreatedAt);
        Assert.NotNull(status.CompletedAt);
        Assert.Equal((null, null, 1, 1), (status.Failure, status.RawFailure, status.TemporaryBounces, status.HardBounces));
        Assert.Equal((DeliveryTransport.Direct, "direct"), (status.Transport, status.RawTransport));
        var first = status.Recipients[0];
        Assert.Equal((0, RecipientState.Bounced, 1, 550, "5.1.1", DeliveryReason.MailboxUnknown),
            (first.Index, first.State, first.AttemptCount, first.SmtpCode, first.EnhancedStatus, first.Reason));
        var second = status.Recipients[1];
        Assert.Equal((RecipientState.Pending, null, null, null, null),
            (second.State, second.SmtpCode, second.EnhancedStatus, second.Reason, second.RawReason));
    }

    [Fact]
    public async Task What_a_newer_server_adds_is_unknown_with_its_text()
    {
        var status = await Read(Status("archived", "\"new_failure\"", "\"pigeon\"", "vanished", "\"cosmic_ray\""));
        Assert.Equal((MessageState.Unknown, "archived"), (status.State, status.RawState));
        Assert.Equal((MessageFailure.Unknown, "new_failure"), (status.Failure, status.RawFailure));
        Assert.Equal((DeliveryTransport.Unknown, "pigeon"), (status.Transport, status.RawTransport));
        Assert.Equal((RecipientState.Unknown, "vanished"), (status.Recipients[0].State, status.Recipients[0].RawState));
        Assert.Equal((DeliveryReason.Unknown, "cosmic_ray"), (status.Recipients[0].Reason, status.Recipients[0].RawReason));
    }

    [Fact]
    public async Task Events_are_typed_and_message_events_have_no_recipient()
    {
        var server = new FakeServer().Then(HttpStatusCode.OK, $$$"""
            {"events":[
              {"specVersion":"1","id":"evt_0192f0c47a3e4c1a9b0e5d2f4a6b8c10","type":"email.accepted","occurredAt":"2026-12-25T10:00:00.123Z",
               "tenantId":"22222222-2222-4222-8222-222222222222","data":{"messageId":"{{{Id}}}","sequence":1,"transport":null,"final":false}},
              {"specVersion":"1","id":"evt_0192f0c47a3e4c1a9b0e5d2f4a6b8c11","type":"email.bounced","occurredAt":"2026-12-25T10:00:01Z",
               "tenantId":"22222222-2222-4222-8222-222222222222","data":{"messageId":"{{{Id}}}","sequence":2,"recipientIndex":0,
               "transport":"tenant_relay","attempt":1,"smtpCode":550,"enhancedStatus":"5.1.1","reason":"mailbox_unknown","final":true}},
              {"specVersion":"1","id":"evt_0192f0c47a3e4c1a9b0e5d2f4a6b8c12","type":"email.opened","occurredAt":"2026-12-25T10:00:02Z",
               "tenantId":"22222222-2222-4222-8222-222222222222","data":{"messageId":"{{{Id}}}","sequence":3,"transport":"direct","final":false,"x":[]}}],
             "nextAfter":3}
            """);
        var page = await server.Client().GetEventsAsync(Id);
        Assert.Equal(3, page.NextAfter);
        Assert.Equal([EmailEventType.Accepted, EmailEventType.Bounced, EmailEventType.Unknown], page.Events.Select(x => x.Type));
        Assert.Equal("email.opened", page.Events[2].RawType);
        var accepted = page.Events[0];
        Assert.Equal((Id, 1, null, null, null, false),
            (accepted.MessageId, accepted.Sequence, accepted.RecipientIndex, accepted.Transport, accepted.Reason, accepted.IsFinal));
        var bounced = page.Events[1];
        Assert.Equal(("evt_0192f0c47a3e4c1a9b0e5d2f4a6b8c11", Guid.Parse("22222222-2222-4222-8222-222222222222"), 0,
            DeliveryTransport.TenantRelay, 1, 550, "5.1.1", DeliveryReason.MailboxUnknown, true),
            (bounced.Id, bounced.TenantId, bounced.RecipientIndex, bounced.Transport, bounced.Attempt, bounced.SmtpCode,
                bounced.EnhancedStatus, bounced.Reason, bounced.IsFinal));
        Assert.Null(bounced.Recipient);
    }

    public static TheoryData<int, string?, RystemErrorCode> Errors() => new()
    {
        { 400, null, RystemErrorCode.None },
        { 400, "invalid_unsubscribe", RystemErrorCode.InvalidUnsubscribe },
        { 400, "invalid_template_variables", RystemErrorCode.InvalidTemplateVariables },
        { 400, "missing_template_variable", RystemErrorCode.MissingTemplateVariable },
        { 400, "invalid_template_variable", RystemErrorCode.InvalidTemplateVariable },
        { 400, "template_rendered_too_large", RystemErrorCode.TemplateRenderedTooLarge },
        { 400, "template_rendered_empty", RystemErrorCode.TemplateRenderedEmpty },
        { 400, "invalid_rendered_subject", RystemErrorCode.InvalidRenderedSubject },
        { 400, "content_mismatch", RystemErrorCode.ContentMismatch },
        { 401, null, RystemErrorCode.None },
        { 403, null, RystemErrorCode.None },
        { 403, "template_unavailable", RystemErrorCode.TemplateUnavailable },
        { 403, "subscription_inactive", RystemErrorCode.SubscriptionInactive },
        { 403, "service_archived", RystemErrorCode.ServiceArchived },
        { 403, "sending_paused", RystemErrorCode.SendingPaused },
        { 404, null, RystemErrorCode.None },
        { 409, "idempotency_conflict", RystemErrorCode.IdempotencyConflict },
        { 409, "recipient_suppressed", RystemErrorCode.RecipientSuppressed },
        { 409, "recipient_unsubscribed", RystemErrorCode.RecipientUnsubscribed },
        { 409, "unsubscribe_unavailable", RystemErrorCode.UnsubscribeUnavailable },
        { 409, "transport_not_configured", RystemErrorCode.TransportNotConfigured },
        { 409, "sender_domain_not_ready", RystemErrorCode.SenderDomainNotReady },
        { 409, "upload_unavailable", RystemErrorCode.UploadUnavailable },
        { 409, "attachment_scan_required", RystemErrorCode.AttachmentScanRequired },
        { 409, "upload_in_progress", RystemErrorCode.UploadInProgress },
        { 409, "something_new", RystemErrorCode.Unknown },
        { 411, null, RystemErrorCode.None },
        { 413, null, RystemErrorCode.None },
        { 413, "attachment_limit_exceeded", RystemErrorCode.AttachmentLimitExceeded },
        { 415, null, RystemErrorCode.None },
        { 415, "unsupported_media_type", RystemErrorCode.UnsupportedMediaType },
        { 422, "too_many_recipients", RystemErrorCode.TooManyRecipients },
        { 422, "content_rejected", RystemErrorCode.ContentRejected },
        { 422, "attachment_limit_exceeded", RystemErrorCode.AttachmentLimitExceeded },
        { 422, "attachments_disabled", RystemErrorCode.AttachmentsDisabled },
        { 422, "malware_detected", RystemErrorCode.MalwareDetected },
        { 429, null, RystemErrorCode.None },
        { 429, "sending_limit_reached", RystemErrorCode.SendingLimitReached },
        { 500, null, RystemErrorCode.None },
        { 503, null, RystemErrorCode.None },
        { 503, "content_check_unavailable", RystemErrorCode.ContentCheckUnavailable },
        { 503, "scanner_unavailable", RystemErrorCode.ScannerUnavailable },
        { 503, "content_storage_unavailable", RystemErrorCode.ContentStorageUnavailable },
        { 503, "storage_capacity_exceeded", RystemErrorCode.StorageCapacityExceeded },
        { 429, "upload_concurrency_limit", RystemErrorCode.UploadConcurrencyLimit },
        { 408, "upload_too_slow", RystemErrorCode.UploadTooSlow }
    };

    [Theory]
    [MemberData(nameof(Errors))]
    public async Task A_refusal_is_typed_with_status_code_and_key(int status, string? code, RystemErrorCode expected)
    {
        var server = new FakeServer().Then((HttpStatusCode)status, code is null ? null : $$"""{"code":"{{code}}"}""");
        var error = await Assert.ThrowsAsync<RystemApiException>(() => server.Client().SendAsync(FakeServer.Message()));
        Assert.Equal(((HttpStatusCode)status, expected, code), (error.StatusCode, error.ErrorCode, error.Code));
        Assert.Equal(server.Requests[0].Headers["Idempotency-Key"], error.IdempotencyKey);
        Assert.Contains(status.ToString(System.Globalization.CultureInfo.InvariantCulture), error.Message, StringComparison.Ordinal);
        if (code is not null) Assert.Contains(code, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Details_of_a_refusal_are_typed()
    {
        async Task<RystemApiException> Refused(int status, string json, params (string, string)[] headers) =>
            await Assert.ThrowsAsync<RystemApiException>(() =>
                new FakeServer().Then((HttpStatusCode)status, json, headers).Client().SendAsync(FakeServer.Message()));

        var variable = await Refused(400, """{"code":"missing_template_variable","variable":"order.id"}""");
        Assert.Equal("order.id", variable.Variable);
        var recipients = await Refused(422, """{"code":"too_many_recipients","maximum":5}""");
        Assert.Equal(5, recipients.MaximumRecipients);
        var limit = await Refused(429, """{"code":"sending_limit_reached","window":"day","retryAfterSeconds":900}""",
            ("Retry-After", "900"));
        Assert.Equal((SendingWindow.Day, "day", TimeSpan.FromSeconds(900)), (limit.Window, limit.RawWindow, limit.RetryAfter));
        var body = await Refused(429, """{"code":"sending_limit_reached","window":"week","retryAfterSeconds":7}""");
        Assert.Equal((SendingWindow.Unknown, "week", TimeSpan.FromSeconds(7)), (body.Window, body.RawWindow, body.RetryAfter));
        var header = await Refused(503, "{}", ("Retry-After", "30"));
        Assert.Equal((TimeSpan.FromSeconds(30), RystemErrorCode.None, null), (header.RetryAfter, header.ErrorCode, header.Code));
    }

    [Theory]
    [InlineData(502, "<html><body>Bad Gateway</body></html>")]
    [InlineData(413, "<html>too large</html>")]
    [InlineData(400, "not json")]
    [InlineData(400, "[1,2]")]
    [InlineData(400, """{"code":7}""")]
    [InlineData(400, """{"code":"<script>alert(1)</script>"}""")]
    public async Task A_body_that_is_not_of_the_service_is_ignored(int status, string body)
    {
        var server = new FakeServer().Then((HttpStatusCode)status, body);
        var error = await Assert.ThrowsAsync<RystemApiException>(() => server.Client().SendAsync(FakeServer.Message()));
        Assert.Equal(((HttpStatusCode)status, RystemErrorCode.None, null), (error.StatusCode, error.ErrorCode, error.Code));
    }

    [Fact]
    public async Task Answers_are_read_up_to_a_bound()
    {
        var large = "{\"code\":\"content_rejected\",\"x\":\"" + new string('a', 70_000) + "\"}";
        var refused = await Assert.ThrowsAsync<RystemApiException>(() =>
            new FakeServer().Then(HttpStatusCode.UnprocessableEntity, large).Client().SendAsync(FakeServer.Message()));
        Assert.Equal(RystemErrorCode.None, refused.ErrorCode);
        var endless = new FakeServer().Then((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new Endless())
        }));
        var error = await Assert.ThrowsAsync<RystemApiException>(() => endless.Client().GetStatusAsync(Id));
        Assert.Equal(HttpStatusCode.OK, error.StatusCode);
    }

    [Theory]
    [InlineData(202, "")]
    [InlineData(202, "{}")]
    [InlineData(202, """{"messageId":"nope","duplicate":false}""")]
    [InlineData(202, """{"messageId":"33333333-3333-4333-8333-333333333333"}""")]
    [InlineData(200, "<html>portal</html>")]
    public async Task An_answer_that_cannot_be_read_leaves_the_outcome_unknown(int status, string body)
    {
        var server = new FakeServer().Then((HttpStatusCode)status, body);
        var error = await Assert.ThrowsAsync<RystemApiException>(() => server.Client().SendAsync(FakeServer.Message()));
        Assert.True(error.MayHaveBeenAccepted);
        Assert.NotNull(error.IdempotencyKey);
    }

    private sealed class Endless : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            Array.Fill(buffer, (byte)' ', offset, count);
            return count;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
