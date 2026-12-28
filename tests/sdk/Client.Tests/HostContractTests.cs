using System.Net;
using System.Text.Json.Nodes;
using Rystem.CommunicationServices.Tests.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Client.Tests;

/// <summary>The client against the real service over PostgreSQL (010-SC-003).</summary>
[Collection(HostCollection.Name)]
public sealed class HostContractTests : IAsyncLifetime
{
    private ServiceLab lab = null!;

    public async Task InitializeAsync() => lab = await ServiceLab.CreateAsync();

    public async Task DisposeAsync() => await lab.DisposeAsync();

    [Fact]
    public async Task A_message_is_accepted_read_and_its_events_listed()
    {
        var client = lab.Client();
        var message = new EmailMessage
        {
            SenderId = lab.SenderId, From = ServiceLab.From, To = ["first@example.org"], Cc = ["copy@example.org"],
            Bcc = ["hidden@example.org"], ReplyTo = ["replies@example.org"], Subject = "Synthetic è 😀",
            TextBody = "Text body", HtmlBody = "<p>Html body</p>",
            Unsubscribe = EmailUnsubscribe.Custom(mailto: "leave@example.org"), IdempotencyKey = "order-1"
        };
        var receipt = await client.SendAsync(message);
        Assert.False(receipt.Duplicate);
        Assert.Equal("order-1", receipt.IdempotencyKey);
        Assert.Null(receipt.TemplateVersion);
        var again = await client.SendAsync(message);
        Assert.Equal((receipt.MessageId, true), (again.MessageId, again.Duplicate));
        Assert.Equal("Synthetic è 😀", await lab.ScalarAsync<string>($"SELECT subject FROM email_outbox WHERE id='{receipt.MessageId}'"));

        var status = await client.GetStatusAsync(receipt.MessageId);
        Assert.Equal((receipt.MessageId, MessageState.Pending, 0, null), (status.MessageId, status.State, status.AttemptCount, status.Failure));
        Assert.Equal(DeliveryTransport.PlatformRelay, status.Transport);
        Assert.Equal([0, 1, 2], status.Recipients.Select(x => x.Index));
        Assert.All(status.Recipients, x => Assert.Equal(RecipientState.Pending, x.State));

        var page = await client.GetEventsAsync(receipt.MessageId);
        var accepted = Assert.Single(page.Events);
        Assert.Equal((EmailEventType.Accepted, receipt.MessageId, 1, false, lab.TenantId),
            (accepted.Type, accepted.MessageId, accepted.Sequence, accepted.IsFinal, accepted.TenantId));
        Assert.Null(page.NextAfter);
        Assert.Empty((await client.GetEventsAsync(receipt.MessageId, after: accepted.Sequence!.Value)).Events);

        var missing = await Assert.ThrowsAsync<RystemApiException>(() => client.GetStatusAsync(Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        var events = await Assert.ThrowsAsync<RystemApiException>(() => client.GetEventsAsync(Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.NotFound, events.StatusCode);
    }

    [Fact]
    public async Task A_template_send_returns_its_version_and_variable_errors_name_the_variable()
    {
        var client = lab.Client();
        EmailMessage Templated(JsonObject? variables, Guid? template = null, int? version = null) => new()
        {
            SenderId = lab.SenderId, From = ServiceLab.From, To = ["first@example.org"],
            Template = new EmailTemplate(template ?? lab.TemplateId) { Variables = variables, Version = version }
        };
        var good = new JsonObject { ["order"] = 42, ["name"] = "Ada" };
        var receipt = await client.SendAsync(Templated(good));
        Assert.Equal(1, receipt.TemplateVersion);
        Assert.Equal("Order 42", await lab.ScalarAsync<string>($"SELECT subject FROM email_outbox WHERE id='{receipt.MessageId}'"));

        async Task<RystemApiException> Refused(EmailMessage message) =>
            await Assert.ThrowsAsync<RystemApiException>(() => client.SendAsync(message));
        var missing = await Refused(Templated(new JsonObject { ["order"] = 1 }));
        Assert.Equal((HttpStatusCode.BadRequest, RystemErrorCode.MissingTemplateVariable, "name"),
            (missing.StatusCode, missing.ErrorCode, missing.Variable));
        Assert.False(missing.MayHaveBeenAccepted);
        var invalid = await Refused(Templated(new JsonObject { ["order"] = 1, ["name"] = new JsonObject() }));
        Assert.Equal((RystemErrorCode.InvalidTemplateVariable, "name"), (invalid.ErrorCode, invalid.Variable));
        Assert.Equal(RystemErrorCode.InvalidTemplateVariables,
            (await Refused(Templated(new JsonObject { ["order"] = 1.5, ["name"] = "Ada" }))).ErrorCode);
        Assert.Equal(RystemErrorCode.InvalidRenderedSubject,
            (await Refused(Templated(new JsonObject { ["order"] = new string('1', 300), ["name"] = "Ada" }))).ErrorCode);
        Assert.Equal(RystemErrorCode.TemplateRenderedTooLarge,
            (await Refused(Templated(new JsonObject { ["order"] = 1, ["name"] = "Ada", ["note"] = new string('a', 8192) }))).ErrorCode);
        var empty = await lab.PublishAsync("Empty", "Subject", "{{#if flag}}x{{/if}}");
        Assert.Equal(RystemErrorCode.TemplateRenderedEmpty,
            (await Refused(Templated(new JsonObject { ["flag"] = false }, empty))).ErrorCode);
        var unknown = await Refused(Templated(good, Guid.NewGuid()));
        Assert.Equal((HttpStatusCode.Forbidden, RystemErrorCode.TemplateUnavailable), (unknown.StatusCode, unknown.ErrorCode));
        Assert.Equal(RystemErrorCode.TemplateUnavailable, (await Refused(Templated(good, version: 2))).ErrorCode);
    }

    [Fact]
    public async Task Every_refusal_of_a_send_is_typed_and_says_nothing_was_accepted()
    {
        var client = lab.Client();
        EmailMessage Change(string? from = null, string[]? to = null, string? subject = null, string? text = null,
            string? html = null, Guid? sender = null, EmailUnsubscribe? unsubscribe = null, string? key = null) => new()
        {
            SenderId = sender ?? lab.SenderId, From = from ?? ServiceLab.From, To = to ?? ["first@example.org"],
            Subject = subject ?? "Synthetic", TextBody = text ?? "Body", HtmlBody = html, Unsubscribe = unsubscribe,
            IdempotencyKey = key
        };
        async Task Refused(EmailMessage message, HttpStatusCode status, RystemErrorCode code, RystemEmailClient? with = null)
        {
            var error = await Assert.ThrowsAsync<RystemApiException>(() => (with ?? client).SendAsync(message));
            Assert.Equal((status, code, false), (error.StatusCode, error.ErrorCode, error.MayHaveBeenAccepted));
        }

        await Refused(Change(), HttpStatusCode.Unauthorized, RystemErrorCode.None, lab.Client(x => x.ApiKey = "rystem_v1_wrong"));
        await Refused(Change(to: ["not an address"]), HttpStatusCode.BadRequest, RystemErrorCode.None);
        await Refused(Change(sender: Guid.NewGuid()), HttpStatusCode.Forbidden, RystemErrorCode.None);
        await Refused(Change(text: new string('a', 40_000), html: new string('b', 40_000)),
            HttpStatusCode.RequestEntityTooLarge, RystemErrorCode.None);
        await Refused(Change(unsubscribe: EmailUnsubscribe.Custom(new Uri("http://insecure.example.org/"))),
            HttpStatusCode.BadRequest, RystemErrorCode.InvalidUnsubscribe);
        await Refused(Change(unsubscribe: EmailUnsubscribe.Hosted), HttpStatusCode.Conflict, RystemErrorCode.UnsubscribeUnavailable);

        await client.SendAsync(Change(key: "used"));
        var conflict = await Assert.ThrowsAsync<RystemApiException>(() => client.SendAsync(Change(subject: "Other", key: "used")));
        Assert.Equal((RystemErrorCode.IdempotencyConflict, "used"), (conflict.ErrorCode, conflict.IdempotencyKey));

        const string administrator = "FROM administrators WHERE username='sdk'";
        await lab.ExecuteAsync($"INSERT INTO email_recipient_suppressions(tenant_id,address,actor_id) SELECT tenant_id,'blocked@example.org',id {administrator}");
        await Refused(Change(to: ["blocked@example.org"]), HttpStatusCode.Conflict, RystemErrorCode.RecipientSuppressed);
        await lab.ExecuteAsync($"INSERT INTO email_unsubscribes(tenant_id,sender_address,address) SELECT tenant_id,'{ServiceLab.From}','gone@example.org' {administrator}");
        await Refused(Change(to: ["gone@example.org"], unsubscribe: EmailUnsubscribe.Custom(mailto: "leave@example.org")),
            HttpStatusCode.Conflict, RystemErrorCode.RecipientUnsubscribed);

        await lab.ExecuteAsync($"INSERT INTO marketplace_subscriptions(subscription_id,tenant_id,state) SELECT 'sdk',tenant_id,'suspended' {administrator}");
        await Refused(Change(), HttpStatusCode.Forbidden, RystemErrorCode.SubscriptionInactive);
        await lab.ExecuteAsync("DELETE FROM marketplace_subscriptions");
        await lab.ExecuteAsync("UPDATE organization_services SET is_default=false, archived_at=clock_timestamp()");
        await Refused(Change(), HttpStatusCode.Forbidden, RystemErrorCode.ServiceArchived);
        await lab.ExecuteAsync("UPDATE organization_services SET is_default=true, archived_at=NULL");

        await lab.ExecuteAsync("DELETE FROM email_transport_configurations");
        await Refused(Change(), HttpStatusCode.Conflict, RystemErrorCode.TransportNotConfigured);
        await lab.ExecuteAsync($"""
            UPDATE email_direct_settings SET enabled=true;
            INSERT INTO email_transport_configurations(tenant_id,selected_kind) SELECT tenant_id,3 {administrator};
            INSERT INTO email_transport_policies(tenant_id,allow_platform_relay,allow_tenant_relay,allow_direct,revision)
                SELECT tenant_id,true,true,true,1 {administrator}
            """);
        await Refused(Change(), HttpStatusCode.Conflict, RystemErrorCode.SenderDomainNotReady);
        await lab.ExecuteAsync("DELETE FROM email_transport_configurations; DELETE FROM email_transport_policies");
        await lab.ExecuteAsync($"INSERT INTO email_transport_configurations(tenant_id,selected_kind) SELECT tenant_id,1 {administrator}");

        // The sending allowance and pause (015).
        await client.SendAsync(Change());
        await lab.ExecuteAsync("UPDATE email_sending_controls SET per_hour=1, per_day=1");
        var allowance = await Assert.ThrowsAsync<RystemApiException>(() => client.SendAsync(Change()));
        Assert.Equal((HttpStatusCode.TooManyRequests, RystemErrorCode.SendingLimitReached), (allowance.StatusCode, allowance.ErrorCode));
        Assert.NotEqual(SendingWindow.Unknown, allowance.Window);
        Assert.True(allowance.RetryAfter > TimeSpan.Zero);
        var recipients = await Assert.ThrowsAsync<RystemApiException>(() =>
            client.SendAsync(Change(to: ["a@example.org", "b@example.org"])));
        Assert.Equal((RystemErrorCode.TooManyRecipients, 1), (recipients.ErrorCode, recipients.MaximumRecipients));
        await lab.ExecuteAsync("UPDATE email_sending_controls SET per_hour=NULL, per_day=NULL, paused_at=clock_timestamp(), pause_automatic=false, pause_reason='x'");
        await Refused(Change(), HttpStatusCode.Forbidden, RystemErrorCode.SendingPaused);
        await lab.ExecuteAsync("UPDATE email_sending_controls SET paused_at=NULL, pause_automatic=NULL, pause_reason=NULL");

        // Request rate, which names no code, and the bounce hold.
        await lab.ExecuteAsync("UPDATE email_api_key_ingress_budget SET started_at=clock_timestamp(),attempts=30");
        var rate = await Assert.ThrowsAsync<RystemApiException>(() => lab.Client(freshWindow: false).SendAsync(Change()));
        Assert.Equal((HttpStatusCode.TooManyRequests, RystemErrorCode.None, TimeSpan.FromSeconds(60), false),
            (rate.StatusCode, rate.ErrorCode, rate.RetryAfter, rate.MayHaveBeenAccepted));
        await lab.ExecuteAsync("INSERT INTO email_bounce_holds(tenant_id) SELECT id FROM tenants WHERE name='Synthetic SDK'");
        var held = await Assert.ThrowsAsync<RystemApiException>(() => client.SendAsync(Change()));
        Assert.Equal((HttpStatusCode.ServiceUnavailable, RystemErrorCode.None, TimeSpan.FromSeconds(60)),
            (held.StatusCode, held.ErrorCode, held.RetryAfter));
        await lab.ExecuteAsync("DELETE FROM email_bounce_holds");

        await using var filter = await FakeRspamd.StartAsync();
        var judged = lab.Client(host: lab.Start(null, ("ContentFilter:Rspamd:Url", filter.Url),
            ("ContentFilter:RefuseWhenUnavailable", "true")));
        filter.Answer = FakeRspamd.Behaviour.RejectAll;
        await Refused(Change(), HttpStatusCode.UnprocessableEntity, RystemErrorCode.ContentRejected, judged);
        filter.Answer = FakeRspamd.Behaviour.Fail;
        await Refused(Change(), HttpStatusCode.ServiceUnavailable, RystemErrorCode.ContentCheckUnavailable, judged);
    }

    [Fact]
    public async Task Every_persisted_state_and_failure_is_typed()
    {
        var client = lab.Client();
        var id = (await client.SendAsync(lab.Message())).MessageId;
        var states = new HashSet<MessageState> { (await client.GetStatusAsync(id)).State };
        var failures = new HashSet<MessageFailure>();
        foreach (var update in new[]
        {
            "state='leased',attempt_count=1,lease_id=gen_random_uuid(),lease_until=clock_timestamp()+interval '1 minute'",
            "state='handing_off'",
            "state='sent',lease_id=NULL,lease_until=NULL,completed_at=clock_timestamp()",
            "state='uncertain',failure_code='handoff_unknown'",
            "state='failed',failure_code='retry_exhausted'", "failure_code='authorization_denied'",
            "failure_code='permanent_failure'", "failure_code='recipient_suppressed'", "failure_code='expired'",
            "failure_code='attachment_rejected'", "failure_code='message_too_large'"
        })
        {
            await lab.ExecuteAsync($"UPDATE email_outbox SET {update} WHERE id='{id}'");
            var status = await client.GetStatusAsync(id);
            states.Add(status.State);
            if (status.Failure is { } failure) failures.Add(failure);
        }
        Assert.Equal(Enum.GetValues<MessageState>().Where(x => x != MessageState.Unknown).Order(), states.Order());
        Assert.Equal(Enum.GetValues<MessageFailure>().Where(x => x != MessageFailure.Unknown).Order(), failures.Order());
    }

    [Fact]
    public async Task The_wire_types_are_those_of_the_published_description()
    {
        var recorded = new Recording();
        var client = lab.Client(handlers: recorded);
        await client.SendAsync(new EmailMessage
        {
            SenderId = lab.SenderId, From = ServiceLab.From, To = ["a@example.org"], Cc = ["b@example.org"],
            Bcc = ["c@example.org"], ReplyTo = ["d@example.org"], Subject = "s", TextBody = "t", HtmlBody = "<p>h</p>",
            Unsubscribe = EmailUnsubscribe.Custom(new Uri("https://example.org/u"), "leave@example.org")
        });
        await client.SendAsync(new EmailMessage
        {
            SenderId = lab.SenderId, From = ServiceLab.From, To = ["a@example.org"],
            Template = new EmailTemplate(lab.TemplateId) { Version = 1, Variables = new JsonObject { ["order"] = 1, ["name"] = "Ada" } }
        });

        await client.SendAsync(new EmailMessage
        {
            SenderId = lab.SenderId, From = ServiceLab.From, To = ["a@example.org"], Subject = "s", TextBody = "t",
            Attachments = [EmailAttachment.FromBytes("a.txt", "a"u8.ToArray(), "text/plain")]
        });

        using var http = new HttpClient(lab.Host.Server.CreateHandler()) { BaseAddress = new Uri("https://localhost/") };
        var document = JsonNode.Parse(await http.GetStringAsync("api/email/openapi.json"))!.AsObject();
        var schemas = document["components"]!["schemas"]!;
        string[] Strings(JsonNode node) => node.AsArray().Where(x => x is not null).Select(x => x!.GetValue<string>()).Order().ToArray();
        string[] Members(string schema) => schemas[schema]!["properties"]!.AsObject()
            .Where(x => x.Value!["type"]?.ToString() != "null").Select(x => x.Key).ToArray();

        var sent = recorded.Bodies.Where(x => x is not null).SelectMany(x => x!.AsObject().Select(member => member.Key)).Distinct().Order();
        Assert.Equal(Members("SubmitRequest").Union(Members("TemplateSubmitRequest")).Order(), sent);
        Assert.Equal(SourceFile.MaximumPerMessage, schemas["SubmitRequest"]!["properties"]!["attachments"]!["maxItems"]!.GetValue<int>());
        Assert.Equal(new[] { "custom", "hosted" }, Strings(schemas["Unsubscribe"]!["properties"]!["mode"]!["enum"]!));

        var codes = schemas.AsObject().Select(x => x.Value!["properties"]?["code"]?["enum"]).OfType<JsonNode>()
            .SelectMany(Strings).Distinct().Order().ToArray();
        var known = Enum.GetValues<RystemErrorCode>().Where(x => x is not (RystemErrorCode.None or RystemErrorCode.Unknown)).ToArray();
        var typed = new List<RystemErrorCode>();
        foreach (var code in codes)
        {
            var server = new FakeServer().Then(HttpStatusCode.Conflict, $$"""{"code":"{{code}}"}""");
            typed.Add((await Assert.ThrowsAsync<RystemApiException>(() => server.Client().SendAsync(FakeServer.Message()))).ErrorCode);
        }
        Assert.Equal(known.Order(), typed.Order());

        async Task Enumeration<T>(JsonNode values, Func<string, Task<T>> read) where T : struct, Enum
        {
            var all = new List<T>();
            foreach (var value in Strings(values)) all.Add(await read(value));
            Assert.Equal(Enum.GetValues<T>().Where(x => Convert.ToInt32(x, System.Globalization.CultureInfo.InvariantCulture) != 0).Order(), all.Order());
        }
        static Task<MessageStatus> Status(string state = "pending", string failure = "expired", string transport = "direct",
            string recipient = "pending", string reason = "expired") => new FakeServer().Then(HttpStatusCode.OK, $$"""
            {"messageId":"{{Guid.NewGuid()}}","state":"{{state}}","attemptCount":0,"createdAt":"2026-12-28T10:00:00Z",
             "completedAt":null,"failure":"{{failure}}","temporaryBounces":0,"hardBounces":0,"transport":"{{transport}}",
             "recipients":[{"index":0,"state":"{{recipient}}","attemptCount":0,"smtpCode":null,"enhancedStatus":null,
             "reason":"{{reason}}","updatedAt":"2026-12-28T10:00:00Z"}]}
            """).Client().GetStatusAsync(Guid.NewGuid());
        var status = schemas["MessageStatus"]!["properties"]!;
        var line = schemas["RecipientStatus"]!["properties"]!;
        await Enumeration(status["state"]!["enum"]!, async x => (await Status(state: x)).State);
        await Enumeration(status["failure"]!["enum"]!, async x => (await Status(failure: x)).Failure!.Value);
        await Enumeration(status["transport"]!["enum"]!, async x => (await Status(transport: x)).Transport!.Value);
        await Enumeration(line["state"]!["enum"]!, async x => (await Status(recipient: x)).Recipients[0].State);
        await Enumeration(line["reason"]!["enum"]!, async x => (await Status(reason: x)).Recipients[0].Reason!.Value);
        var types = schemas["MailEvent"]!["properties"]!["type"]!["enum"]!.DeepClone().AsArray();
        // The test notification of a webhook is not listed for messages.
        types.Add("webhook.test");
        await Enumeration(types, async x => (await new FakeServer().Then(HttpStatusCode.OK, $$$"""
            {"events":[{"specVersion":"1","id":"evt_1","type":"{{{x}}}","occurredAt":"2026-12-28T10:00:00Z",
             "tenantId":"{{{Guid.NewGuid()}}}","data":{}}],"nextAfter":null}
            """).Client().GetEventsAsync(Guid.NewGuid())).Events[0].Type);
        // The headers of an upload are the parameters the description requires, plus the content headers.
        var parameters = document["paths"]!["/api/email/uploads"]!["post"]!["parameters"]!.AsArray()
            .Select(x => x!["$ref"] is { } reference
                ? document["components"]!["parameters"]![reference.ToString().Split('/')[^1]]! : x)
            .Select(x => x["name"]!.ToString()).Order();
        Assert.Equal(parameters, recorded.UploadHeaders.Where(x => x is "Idempotency-Key" || x.StartsWith("Rystem-", StringComparison.Ordinal)).Order());
        var upload = schemas["UploadedFile"]!["properties"]!;
        static Task<StagedUpload?> Upload(string state = "ready", string scan = "clean") => new FakeServer().Then(HttpStatusCode.OK, $$"""
            {"uploadId":"{{Guid.NewGuid()}}","state":"{{state}}","length":1,"sha256":"00","scan":"{{scan}}",
             "expiresAt":"2026-12-28T10:00:00Z"}
            """).Client().GetUploadAsync(Guid.NewGuid());
        await Enumeration(upload["state"]!["enum"]!, async x => (await Upload(state: x))!.State);
        await Enumeration(upload["scan"]!["enum"]!, async x => (await Upload(scan: x))!.Scan!.Value);
        await Enumeration(schemas["SendingLimitError"]!["properties"]!["window"]!["enum"]!, async x =>
            (await Assert.ThrowsAsync<RystemApiException>(() => new FakeServer()
                .Then(HttpStatusCode.TooManyRequests, $$"""{"code":"sending_limit_reached","window":"{{x}}"}""")
                .Client().SendAsync(FakeServer.Message()))).Window!.Value);
    }

    private sealed class Recording : DelegatingHandler
    {
        public List<JsonNode?> Bodies { get; } = [];
        public string[] UploadHeaders { get; private set; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is { } content && content.Headers.ContentType?.MediaType == "application/json")
                Bodies.Add(JsonNode.Parse(await content.ReadAsStringAsync(ct)));
            if (request.RequestUri!.AbsolutePath == "/api/email/uploads")
                UploadHeaders = request.Headers.Select(x => x.Key).ToArray();
            return await base.SendAsync(request, ct);
        }
    }
}
