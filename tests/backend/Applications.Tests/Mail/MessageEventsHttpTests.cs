using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using Rystem.CommunicationServices.Domains;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Polling recipient outcomes and events with the key that sent the message (003-AC-12, 003-AC-13).</summary>
[Collection("DKIM signing")]
public sealed class MessageEventsHttpTests : PostgresHostFixture
{
    private const string Messages = "/api/email/messages";
    private const string First = "first@example.org", Second = "second@example.net";
    private static CancellationToken Ct => CancellationToken.None;

    private sealed class Sending(DeliveryLab lab, WebApplicationFactory<Program> host, string secret, Guid key) : IAsyncDisposable
    {
        public DeliveryLab Lab => lab;
        public Guid Key => key;
        public HttpClient Client { get; } = host.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });

        public async Task<(HttpStatusCode Status, JsonElement Body)> GetAsync(string path, string? credential = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Authorization = new("Bearer", credential ?? secret);
            using var response = await Client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
        }

        public async Task<JsonElement> ReadAsync(string path)
        {
            var (status, body) = await GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, status);
            return body;
        }

        public async Task<Guid> SubmitAsync(string idempotency, string body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Messages)
                { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.Authorization = new("Bearer", secret);
            request.Headers.Add("Idempotency-Key", idempotency);
            using var response = await Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("messageId").GetGuid();
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await host.DisposeAsync();
            await lab.DisposeAsync();
        }
    }

    private async Task<Sending> SendingAsync()
    {
        var lab = await DeliveryLab.CreateAsync(ScopedConnection, schema);
        var issued = await lab.Keys.IssueAsync(lab.Actor, "Polling", 30,
            [new("email.send", GrantTarget.Sender, lab.SenderId)], Ct);
        var secret = issued.Credential!.RevealOnce()!;
        var ingress = await lab.RoleAsync("rystem_api_key_ingress_reserve(integer)");
        var authentication = await lab.RoleAsync("rystem_api_key_auth_lookup(uuid),rystem_api_key_auth_current(uuid,uuid)");
        var authorization = await lab.RoleAsync("rystem_api_key_send_snapshot(uuid,uuid,uuid), "
            + "rystem_api_key_send_current(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint)");
        var enqueue = await lab.RoleAsync(DeliveryLab.EnqueueFunctions);
        var status = await lab.RoleAsync("rystem_api_key_outbox_status(uuid,uuid,uuid)");
        var statusRole = new NpgsqlConnectionStringBuilder(status).Username;
        await lab.ExecuteAsync($"""
            DO $grant$
            DECLARE item regprocedure;
            BEGIN
                FOR item IN SELECT p.oid::regprocedure FROM pg_proc p WHERE p.pronamespace='{schema}'::regnamespace
                    AND p.proname IN ('rystem_api_key_outbox_recipients','rystem_api_key_outbox_events')
                LOOP EXECUTE format('GRANT EXECUTE ON FUNCTION %s TO {statusRole}', item); END LOOP;
            END $grant$
            """);
        var host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            foreach (var (key, value) in new Dictionary<string, string>
            {
                ["ConnectionStrings:Postgres"] = ScopedConnection,
                ["Administration:InitialPassword"] = "test-initial-secret-123456",
                ["Administration:AllowDevelopmentDefaults"] = "false",
                ["Administration:RequireMfa"] = "false",
                ["EmailPublicApi:Enabled"] = "true",
                ["EmailOutbox:RetentionEnabled"] = "false",
                ["EmailDns:RefreshEnabled"] = "false",
                ["ConnectionStrings:PostgresApiKeyIngress"] = ingress,
                ["ConnectionStrings:PostgresApiKeyAuthentication"] = authentication,
                ["ConnectionStrings:PostgresApiKeySendAuthorization"] = authorization,
                ["ConnectionStrings:PostgresEmailOutbox"] = enqueue,
                ["ConnectionStrings:PostgresOutboxStatus"] = status
            }) builder.UseSetting(key, value);
        });
        return new(lab, host, secret, issued.Key!.Id);
    }

    private static string Request(Sending sending) => JsonSerializer.Serialize(new
    {
        senderId = sending.Lab.SenderId, from = "sender@mail.test", recipients = new[] { First }, cc = new[] { Second },
        subject = "Confidential subject", textBody = "Confidential body"
    });

    private static string[] Values(JsonElement items, params string[] path) => items.EnumerateArray().Select(item =>
    {
        var value = path.Aggregate(item, (current, name) => current.GetProperty(name));
        return value.ValueKind == JsonValueKind.Null ? "-" : value.ToString();
    }).ToArray();

    private static string[] Members(JsonElement item) => item.EnumerateObject().Select(x => x.Name).ToArray();

    [Fact]
    public async Task Recipient_outcomes_and_events_are_returned_without_addresses_or_content()
    {
        await using var sending = await SendingAsync();
        var lab = sending.Lab;
        var message = await sending.SubmitAsync("poll", Request(sending));
        var queued = await sending.ReadAsync($"{Messages}/{message}");
        Assert.Equal(["messageId", "state", "attemptCount", "createdAt", "completedAt", "failure", "temporaryBounces",
            "hardBounces", "transport", "recipients"], Members(queued));
        Assert.Equal(("pending", "platform_relay"), (queued.GetProperty("state").GetString(),
            queued.GetProperty("transport").GetString()));
        Assert.Equal(["pending", "pending"], Values(queued.GetProperty("recipients"), "state"));

        await using var peer = new FakeSmtpPeer();
        peer.Replies["RCPT:" + Second] = "550 5.1.1 No such user here";
        await lab.Deployment(peer).RunOnceAsync(Ct);

        var found = await sending.ReadAsync($"{Messages}/{message}");
        var recipients = found.GetProperty("recipients");
        Assert.Equal(["index", "state", "attemptCount", "smtpCode", "enhancedStatus", "reason", "updatedAt"],
            Members(recipients[0]));
        Assert.Equal(["0", "1"], Values(recipients, "index"));
        Assert.Equal(["relayed", "bounced"], Values(recipients, "state"));
        Assert.Equal(["1", "1"], Values(recipients, "attemptCount"));
        Assert.Equal(["250", "550"], Values(recipients, "smtpCode"));
        Assert.Equal(["2.0.0", "5.1.1"], Values(recipients, "enhancedStatus"));
        Assert.Equal(["-", "mailbox_unknown"], Values(recipients, "reason"));

        var page = await sending.ReadAsync($"{Messages}/{message}/events");
        var events = page.GetProperty("events");
        Assert.Equal(JsonValueKind.Null, page.GetProperty("nextAfter").ValueKind);
        Assert.Equal(["email.accepted", "email.relayed", "email.bounced"], Values(events, "type"));
        Assert.Equal(["1", "2", "3"], Values(events, "data", "sequence"));
        Assert.Equal(["specVersion", "id", "type", "occurredAt", "tenantId", "data"], Members(events[2]));
        Assert.Equal(["messageId", "sequence", "recipientIndex", "transport", "attempt", "smtpCode", "enhancedStatus",
            "reason", "final"], Members(events[2].GetProperty("data")));
        Assert.StartsWith("evt_", events[2].GetProperty("id").GetString());
        Assert.Equal(lab.TenantId, events[2].GetProperty("tenantId").GetGuid());
        Assert.Equal(message, events[2].GetProperty("data").GetProperty("messageId").GetGuid());
        foreach (var text in new[] { found.GetRawText(), page.GetRawText() })
            foreach (var secret in new[] { "example.", "Confidential", "No such user", "poll" })
                Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Events_are_read_page_by_page_after_a_sequence()
    {
        await using var sending = await SendingAsync();
        var message = await sending.SubmitAsync("pages", Request(sending));
        await using var peer = new FakeSmtpPeer();
        await sending.Lab.Deployment(peer).RunOnceAsync(Ct);
        async Task<(string[] Sequences, string Next)> PageAsync(string query)
        {
            var page = await sending.ReadAsync($"{Messages}/{message}/events{query}");
            return (Values(page.GetProperty("events"), "data", "sequence"), page.GetProperty("nextAfter").GetRawText());
        }

        var first = await PageAsync("?limit=2");
        Assert.Equal(["1", "2"], first.Sequences);
        Assert.Equal("2", first.Next);
        var second = await PageAsync("?after=2&limit=2");
        Assert.Equal(["3"], second.Sequences);
        Assert.Equal("null", second.Next);
        Assert.Empty((await PageAsync("?after=3")).Sequences);
        Assert.Equal(["1", "2", "3"], (await PageAsync("?limit=100")).Sequences);
        foreach (var query in new[] { "?limit=0", "?limit=101", "?limit=x", "?after=-1", "?after=x", "?limit=1&limit=2" })
            Assert.Equal(HttpStatusCode.BadRequest, (await sending.GetAsync($"{Messages}/{message}/events{query}")).Status);
    }

    [Fact]
    public async Task Another_key_and_an_unknown_message_look_the_same_and_a_revoked_key_reads_nothing()
    {
        await using var sending = await SendingAsync();
        var lab = sending.Lab;
        var message = await sending.SubmitAsync("scope", Request(sending));
        var other = (await lab.Keys.IssueAsync(lab.Actor, "Other", 30,
            [new("email.send", GrantTarget.Sender, lab.SenderId)], Ct)).Credential!.RevealOnce()!;

        foreach (var path in new[] { "", "/events" })
        {
            Assert.Equal(HttpStatusCode.OK, (await sending.GetAsync($"{Messages}/{message}{path}")).Status);
            Assert.Equal((HttpStatusCode.NotFound, JsonValueKind.Undefined),
                Shape(await sending.GetAsync($"{Messages}/{message}{path}", other)));
            Assert.Equal((HttpStatusCode.NotFound, JsonValueKind.Undefined),
                Shape(await sending.GetAsync($"{Messages}/{Guid.NewGuid()}{path}")));
        }
        await lab.Keys.RevokeAsync(lab.Actor, sending.Key, Ct);
        foreach (var path in new[] { "", "/events" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await sending.GetAsync($"{Messages}/{message}{path}")).Status);

        static (HttpStatusCode, JsonValueKind) Shape((HttpStatusCode Status, JsonElement Body) answer) =>
            (answer.Status, answer.Body.ValueKind);
    }

    [Fact]
    public async Task The_recipient_state_follows_every_later_change()
    {
        await using var sending = await SendingAsync();
        var lab = sending.Lab;
        var message = await sending.SubmitAsync("states", Request(sending));
        async Task<string> StatesAsync() => string.Join(' ', (await sending.ReadAsync($"{Messages}/{message}"))
            .GetProperty("recipients").EnumerateArray().Select(x => $"{x.GetProperty("state").GetString()}:"
                + $"{x.GetProperty("smtpCode").GetRawText()}:{x.GetProperty("reason").GetString()}"));
        Task SetAsync(int ordinal, string change) => lab.ExecuteAsync(
            $"UPDATE email_outbox_recipients SET {change} WHERE message_id='{message}' AND ordinal={ordinal}");

        await SetAsync(1, "state='deferred', reply_code=451, enhanced_status='4.7.1'");
        await SetAsync(2, "state='uncertain'");
        Assert.Equal("deferred:451:throttled uncertain:null:handoff_unknown", await StatesAsync());

        await SetAsync(1, "state='expired'");
        await SetAsync(2, "state='accepted', reply_code=250");
        Assert.Equal("failed:451:expired relayed:250:", await StatesAsync());

        // A later report says more than the acceptance did; its reply code is not the acceptance's.
        await lab.ExecuteAsync($"SELECT rystem_api_key_bounce_record('{lab.TenantId}','{message}','{Second}',1)");
        Assert.Equal("failed:451:expired deferred:null:temporary", await StatesAsync());
        await lab.ExecuteAsync($"SELECT rystem_api_key_bounce_record('{lab.TenantId}','{message}','{Second}',2)");
        Assert.Equal("failed:451:expired bounced:null:mailbox_unknown", await StatesAsync());

        // Events are kept for 30 days: without them the state is still derived from the recipient.
        await lab.ExecuteAsync("DELETE FROM email_events");
        Assert.Equal("failed:451:expired bounced:null:rejected", await StatesAsync());
        Assert.Empty((await sending.ReadAsync($"{Messages}/{message}/events")).GetProperty("events").EnumerateArray());

        await lab.ExecuteAsync("UPDATE email_outbox_deliveries SET kind=3");
        await lab.ExecuteAsync($"DELETE FROM email_recipient_bounces WHERE message_id='{message}'");
        var direct = await sending.ReadAsync($"{Messages}/{message}");
        Assert.Equal("direct", direct.GetProperty("transport").GetString());
        Assert.Equal(["failed", "delivered"], Values(direct.GetProperty("recipients"), "state"));
    }
}
