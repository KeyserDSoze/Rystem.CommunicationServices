using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Mail;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Webhook administration over HTTP, and the worker of a host that is told to dispatch (003-FR-006,
/// FR-007, FR-009, FR-020, FR-024, 003-AC-06 to AC-10).</summary>
[Collection("DKIM signing")]
public sealed class WebhookAdminHttpTests : PostgresHostFixture
{
    private const string Webhooks = "/api/admin/email/webhooks";
    private const string OrganizationPassword = "tenant-replacement-password-123";
    private const string Url = "https://hooks.example.com/a";
    private readonly FakeHostResolver resolver = new();
    private readonly string key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private WebApplicationFactory<Program> Host(bool administers = true, bool dispatches = false,
        WebhookDestinationOptions? destinations = null)
    {
        resolver.Records["hooks.example.com"] = ["93.184.215.14"];
        resolver.Records["receiver.test"] = ["127.0.0.1"];
        return MakeFactory(Initial).WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MailEvents:WebhooksEnabled"] = administers ? "true" : "false",
                ["MailEvents:WebhookDispatchEnabled"] = dispatches ? "true" : "false",
                ["MailEvents:SecretKeyId"] = "synthetic",
                ["MailEvents:SecretKey"] = key,
                ["MailEvents:LabAllowPrivateDestinations"] = destinations is null ? "false" : "true",
                ["ConnectionStrings:PostgresWebhookDispatch"] = ScopedConnection
            }));
            builder.ConfigureServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IHostResolver>(resolver));
                if (destinations is not null) services.Replace(ServiceDescriptor.Singleton(destinations));
            });
        });
    }

    [Fact]
    public async Task While_webhooks_are_off_every_route_says_so_and_the_session_offers_nothing()
    {
        await using var host = Host(administers: false);
        using var client = await SignedInAsync(host);
        var id = Guid.NewGuid();

        await Refused(await client.GetAsync(Webhooks), HttpStatusCode.NotFound, "feature_disabled");
        await Refused(await client.GetAsync($"{Webhooks}/{id}/deliveries"), HttpStatusCode.NotFound, "feature_disabled");
        foreach (var path in new[] { "", $"/{id}", $"/{id}/enabled", $"/{id}/delete", $"/{id}/test", $"/{id}/rotate-secret",
            $"/{id}/deliveries/{id}/redeliver", $"/{id}/replay" })
            await Refused(await SendAsync(client, Webhooks + path, new { }), HttpStatusCode.NotFound, "feature_disabled");
        var session = await client.GetFromJsonAsync<JsonElement>("/api/admin/auth/me");
        Assert.False(session.TryGetProperty("webhooks", out _));
    }

    [Fact]
    public async Task An_administrator_manages_an_endpoint_and_reads_its_secret_only_once()
    {
        await using var host = Host();
        using var client = await SignedInAsync(host);
        Assert.True((await client.GetFromJsonAsync<JsonElement>("/api/admin/auth/me")).GetProperty("webhooks").GetBoolean());
        Assert.Equal("[]", await (await client.GetAsync(Webhooks)).Content.ReadAsStringAsync());

        using var created = await SendAsync(client, Webhooks, new { url = Url, includeRecipient = false });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.True(created.Headers.CacheControl?.NoStore);
        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        var (id, secret) = (body.GetProperty("id").GetGuid(), body.GetProperty("secret").GetString()!);
        Assert.Equal(32, WebhookSignature.ParseSecret(secret)!.Length);

        var listed = await (await client.GetAsync(Webhooks)).Content.ReadAsStringAsync();
        Assert.DoesNotContain("whsec_", listed, StringComparison.Ordinal);
        Assert.DoesNotContain("secret\"", listed, StringComparison.Ordinal);
        var endpoint = Assert.Single(JsonDocument.Parse(listed).RootElement.EnumerateArray());
        Assert.Equal((id, Url, "pending", 1L, false), (endpoint.GetProperty("id").GetGuid(), endpoint.GetProperty("url").GetString(),
            endpoint.GetProperty("state").GetString(), endpoint.GetProperty("version").GetInt64(),
            endpoint.GetProperty("testing").GetBoolean()));
        Assert.Equal(JsonValueKind.Null, endpoint.GetProperty("types").ValueKind);

        await Accepted(await SendAsync(client, $"{Webhooks}/{id}/test", new { }), HttpStatusCode.Accepted);
        Assert.True((await ListedAsync(client, id)).GetProperty("testing").GetBoolean());
        await Accepted(await SendAsync(client, $"{Webhooks}/{id}",
            new { url = Url, types = new[] { "email.bounced" }, includeRecipient = true, expectedVersion = 1 }), HttpStatusCode.NoContent);
        var changed = await ListedAsync(client, id);
        Assert.Equal((2L, true, "email.bounced"), (changed.GetProperty("version").GetInt64(),
            changed.GetProperty("includeRecipient").GetBoolean(), changed.GetProperty("types")[0].GetString()));

        using var rotated = await SendAsync(client, $"{Webhooks}/{id}/rotate-secret", new { overlapHours = 24, expectedVersion = 2 });
        Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
        Assert.True(rotated.Headers.CacheControl?.NoStore);
        var next = (await rotated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!;
        Assert.NotEqual(secret, next);
        Assert.NotEqual(JsonValueKind.Null, (await ListedAsync(client, id)).GetProperty("previousSecretExpiresAt").ValueKind);

        await Accepted(await SendAsync(client, $"{Webhooks}/{id}/enabled", new { enabled = false, expectedVersion = 3 }),
            HttpStatusCode.NoContent);
        Assert.Equal(("disabled", "administrator"), ((await ListedAsync(client, id)).GetProperty("state").GetString(),
            (await ListedAsync(client, id)).GetProperty("disabledReason").GetString()));
        await Accepted(await SendAsync(client, $"{Webhooks}/{id}/delete", new { expectedVersion = 4 }), HttpStatusCode.NoContent);
        Assert.Equal("[]", await (await client.GetAsync(Webhooks)).Content.ReadAsStringAsync());

        var audit = await client.GetFromJsonAsync<JsonElement>("/api/admin/organizations/current/audit?limit=100");
        var actions = audit.EnumerateArray().Select(x => x.GetProperty("action").GetString()!)
            .Where(x => x.StartsWith("webhook.", StringComparison.Ordinal)).Order().ToArray();
        Assert.Equal(["webhook.created", "webhook.deleted", "webhook.disabled", "webhook.secret_rotated", "webhook.tested",
            "webhook.updated"], actions);
    }

    [Fact]
    public async Task Refusals_are_stable_codes_and_another_organization_is_not_told_apart_from_nothing()
    {
        await using var host = Host();
        using var client = await SignedInAsync(host);
        using var anonymous = Client(host);
        await Refused(await anonymous.GetAsync(Webhooks), HttpStatusCode.Unauthorized, "unauthorized");
        await Refused(await client.PostAsJsonAsync(Webhooks, new { url = Url }), HttpStatusCode.BadRequest, "csrf_invalid");

        foreach (var url in new[] { "http://hooks.example.com/a", "https://10.0.0.1/a", "https://rebound.example.com/a", "" })
            await Refused(await SendAsync(client, Webhooks, new { url }), HttpStatusCode.BadRequest, "webhook_url_not_allowed");
        await Refused(await SendAsync(client, Webhooks, new { url = Url, types = new[] { "email.opened" } }),
            HttpStatusCode.BadRequest, "invalid_request");
        await Refused(await SendAsync(client, Webhooks, new { url = Url, surprise = 1 }), HttpStatusCode.BadRequest,
            "invalid_request");
        var ids = new List<Guid>();
        for (var i = 0; i < 5; i++) ids.Add(await CreateAsync(client, $"{Url}{i}"));
        await Refused(await SendAsync(client, Webhooks, new { url = Url }), HttpStatusCode.Conflict, "limit_reached");

        var id = ids[0];
        await Refused(await SendAsync(client, $"{Webhooks}/{id}", new { url = Url, includeRecipient = false, expectedVersion = 9 }),
            HttpStatusCode.Conflict, "version_conflict");
        await Refused(await SendAsync(client, $"{Webhooks}/{id}", new { url = Url }), HttpStatusCode.BadRequest, "invalid_request");
        await Refused(await SendAsync(client, $"{Webhooks}/{id}/enabled", new { expectedVersion = 1 }),
            HttpStatusCode.BadRequest, "invalid_request");
        await Refused(await SendAsync(client, $"{Webhooks}/{id}/rotate-secret", new { overlapHours = 169, expectedVersion = 1 }),
            HttpStatusCode.BadRequest, "invalid_request");
        await Refused(await SendAsync(client, $"{Webhooks}/{id}/replay",
            new { from = DateTimeOffset.UtcNow.AddHours(-1), to = DateTimeOffset.UtcNow }), HttpStatusCode.Conflict, "webhook_inactive");
        await Refused(await SendAsync(client, $"{Webhooks}/{id}/replay", new { to = DateTimeOffset.UtcNow }),
            HttpStatusCode.BadRequest, "invalid_request");
        await Refused(await client.GetAsync($"{Webhooks}/{id}/deliveries?state=other"), HttpStatusCode.BadRequest, "invalid_request");
        await Refused(await client.GetAsync($"{Webhooks}/{id}/deliveries?limit=101"), HttpStatusCode.BadRequest, "invalid_request");
        await Refused(await client.GetAsync($"{Webhooks}/{Guid.NewGuid()}/deliveries"), HttpStatusCode.NotFound, "not_found");

        using var other = await OtherOrganizationAsync(host, client);
        Assert.Equal("[]", await (await other.GetAsync(Webhooks)).Content.ReadAsStringAsync());
        foreach (var target in new[] { id, Guid.NewGuid() })
        {
            await Refused(await other.GetAsync($"{Webhooks}/{target}/deliveries"), HttpStatusCode.NotFound, "not_found");
            await Refused(await SendAsync(other, $"{Webhooks}/{target}",
                new { url = Url, includeRecipient = false, expectedVersion = 1 }), HttpStatusCode.NotFound, "not_found");
            await Refused(await SendAsync(other, $"{Webhooks}/{target}/enabled", new { enabled = false, expectedVersion = 1 }),
                HttpStatusCode.NotFound, "not_found");
            await Refused(await SendAsync(other, $"{Webhooks}/{target}/delete", new { expectedVersion = 1 }),
                HttpStatusCode.NotFound, "not_found");
            await Refused(await SendAsync(other, $"{Webhooks}/{target}/test", new { }), HttpStatusCode.NotFound, "not_found");
            await Refused(await SendAsync(other, $"{Webhooks}/{target}/rotate-secret", new { expectedVersion = 1 }),
                HttpStatusCode.NotFound, "not_found");
            await Refused(await SendAsync(other, $"{Webhooks}/{target}/deliveries/{Guid.NewGuid()}/redeliver", new { }),
                HttpStatusCode.NotFound, "not_found");
            await Refused(await SendAsync(other, $"{Webhooks}/{target}/replay",
                new { from = DateTimeOffset.UtcNow.AddHours(-1), to = DateTimeOffset.UtcNow }), HttpStatusCode.NotFound, "not_found");
        }
        Assert.Equal(1L, (await ListedAsync(client, id)).GetProperty("version").GetInt64());

        HttpResponseMessage? last = null;
        for (var i = 0; i < 11; i++) last = await SendAsync(client, $"{Webhooks}/{id}/test", new { });
        Assert.Equal(TimeSpan.FromSeconds(60), last!.Headers.RetryAfter!.Delta);
        await Refused(last, HttpStatusCode.TooManyRequests, "throttled");
    }

    [Fact]
    public async Task Deliveries_are_read_queued_again_and_replayed()
    {
        await using var host = Host();
        using var client = await SignedInAsync(host);
        var tenant = (await client.GetFromJsonAsync<JsonElement>("/api/admin/auth/me")).GetProperty("tenantId").GetGuid();
        var id = await CreateAsync(client, Url);
        await ExecuteAsync($"UPDATE email_webhook_endpoints SET state='active' WHERE id='{id}'");
        var message = Guid.NewGuid();
        await ExecuteAsync($"SELECT rystem_mail_event_append('{tenant}','email.bounced','{message}',0,1::smallint,1,550::smallint,'5.1.1','mailbox_unknown','one')");

        var page = await client.GetFromJsonAsync<JsonElement>($"{Webhooks}/{id}/deliveries");
        var delivery = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal(("email.bounced", "pending", 0, false), (delivery.GetProperty("type").GetString(),
            delivery.GetProperty("state").GetString(), delivery.GetProperty("attempts").GetInt32(),
            delivery.GetProperty("replayed").GetBoolean()));
        Assert.StartsWith("evt_", delivery.GetProperty("eventId").GetString());
        Assert.Equal(JsonValueKind.Null, page.GetProperty("next").ValueKind);
        var deliveryId = delivery.GetProperty("id").GetGuid();
        var again = $"{Webhooks}/{id}/deliveries/{deliveryId}/redeliver";
        await Refused(await SendAsync(client, again, new { }), HttpStatusCode.Conflict, "webhook_delivery_pending");

        await ExecuteAsync("UPDATE email_webhook_deliveries SET state='failed',completed_at=clock_timestamp()");
        await Accepted(await SendAsync(client, again, new { }), HttpStatusCode.Accepted);
        var first = await client.GetFromJsonAsync<JsonElement>($"{Webhooks}/{id}/deliveries?limit=1");
        var next = first.GetProperty("next").GetGuid();
        var second = await client.GetFromJsonAsync<JsonElement>($"{Webhooks}/{id}/deliveries?limit=1&before={next}");
        Assert.Equal(deliveryId, second.GetProperty("items")[0].GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, second.GetProperty("next").ValueKind);
        Assert.Single((await client.GetFromJsonAsync<JsonElement>($"{Webhooks}/{id}/deliveries?state=failed")).GetProperty("items")
            .EnumerateArray());

        await ExecuteAsync("UPDATE email_webhook_deliveries SET state='cancelled',completed_at=clock_timestamp() WHERE state='pending'");
        var window = new { from = DateTimeOffset.UtcNow.AddHours(-1), to = DateTimeOffset.UtcNow.AddMinutes(1) };
        using var replayed = await SendAsync(client, $"{Webhooks}/{id}/replay", window);
        Assert.Equal(HttpStatusCode.Accepted, replayed.StatusCode);
        Assert.Equal(1, (await replayed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("queued").GetInt32());
        await Refused(await SendAsync(client, $"{Webhooks}/{id}/replay", window), HttpStatusCode.Conflict, "replay_running");
    }

    [Fact]
    public async Task A_replay_past_the_quota_of_the_day_is_too_many_requests_with_a_code_of_its_own()
    {
        await using var host = Host();
        using var client = await SignedInAsync(host);
        var tenant = (await client.GetFromJsonAsync<JsonElement>("/api/admin/auth/me")).GetProperty("tenantId").GetGuid();
        var id = await CreateAsync(client, Url);
        await ExecuteAsync($"UPDATE email_webhook_endpoints SET state='active' WHERE id='{id}'");
        await ExecuteAsync($"INSERT INTO email_events(tenant_id,type,message_id,sequence,dedupe_key) "
            + $"SELECT '{tenant}','email.relayed',gen_random_uuid(),1,'bulk'||n FROM generate_series(1,10000) n");
        var window = new { from = DateTimeOffset.UtcNow.AddHours(-1), to = DateTimeOffset.UtcNow.AddMinutes(1) };
        for (var i = 0; i < 5; i++)
        {
            await Accepted(await SendAsync(client, $"{Webhooks}/{id}/replay", window), HttpStatusCode.Accepted);
            await ExecuteAsync("UPDATE email_webhook_deliveries SET state='succeeded',completed_at=clock_timestamp() "
                + "WHERE state='pending'");
        }

        await Refused(await SendAsync(client, $"{Webhooks}/{id}/replay", window), HttpStatusCode.TooManyRequests,
            "replay_quota_exceeded");
    }

    [Fact]
    public async Task A_host_told_to_dispatch_delivers_a_test_and_the_events_that_follow()
    {
        await using var receiver = await WebhookTestReceiver.StartAsync("receiver.test");
        await using var host = Host(dispatches: true, destinations:
            new WebhookDestinationOptions(AllowPrivate: true, AllowAnyPort: true) { TrustPolicy = receiver.Trust });
        using var client = await SignedInAsync(host);
        var tenant = (await client.GetFromJsonAsync<JsonElement>("/api/admin/auth/me")).GetProperty("tenantId").GetGuid();
        using var created = await SendAsync(client, Webhooks, new { url = receiver.Url() });
        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        var (id, secret) = (body.GetProperty("id").GetGuid(), body.GetProperty("secret").GetString()!);

        await Accepted(await SendAsync(client, $"{Webhooks}/{id}/test", new { }), HttpStatusCode.Accepted);
        await UntilAsync(async () => (await ListedAsync(client, id)).GetProperty("state").GetString() == "active");
        await ExecuteAsync($"SELECT rystem_mail_event_append('{tenant}','email.delivered','{Guid.NewGuid()}',0,3::smallint,1,250::smallint,NULL,NULL,'one')");
        await UntilAsync(() => Task.FromResult(receiver.Requests.Count == 2));

        foreach (var request in receiver.Requests)
            Assert.True(WebhookSignature.Verify(WebhookSignature.ParseSecret(secret)!, request.Headers["webhook-id"],
                request.Headers["webhook-timestamp"], request.Headers["webhook-signature"], request.Body, DateTimeOffset.UtcNow));
        Assert.Equal("email.delivered",
            JsonDocument.Parse(receiver.Requests[1].Body).RootElement.GetProperty("type").GetString());
    }

    private static async Task UntilAsync(Func<Task<bool>> met)
    {
        for (var i = 0; i < 200; i++)
        {
            if (await met()) return;
            await Task.Delay(100);
        }
        Assert.Fail("The dispatcher did not get there in time.");
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>The first administrator, of the organization of the platform itself.</summary>
    private async Task<HttpClient> SignedInAsync(WebApplicationFactory<Program> host)
    {
        var client = Client(host);
        Assert.Equal(HttpStatusCode.OK, (await Login(client, Initial)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Post(client, "password",
            new { oldPassword = Initial, newPassword = Replacement }, await Csrf(client))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Login(client, Replacement)).StatusCode);
        return client;
    }

    private async Task<HttpClient> OtherOrganizationAsync(WebApplicationFactory<Program> host, HttpClient platform)
    {
        const string initial = "tenant-initial-secret-123";
        using var created = await SendAsync(platform, "/api/admin/organizations",
            new { name = "Other", username = "admin", initialPassword = initial });
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var client = Client(host);
        async Task SignIn(string password) => Assert.Equal(HttpStatusCode.OK,
            (await Post(client, "login", new { tenantId = id, username = "admin", password }, await Csrf(client))).StatusCode);
        await SignIn(initial);
        Assert.Equal(HttpStatusCode.NoContent, (await Post(client, "password",
            new { oldPassword = initial, newPassword = OrganizationPassword }, await Csrf(client))).StatusCode);
        await SignIn(OrganizationPassword);
        return client;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string path, object payload)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-CSRF-TOKEN", await Csrf(client));
        return await client.SendAsync(request);
    }

    private static async Task<Guid> CreateAsync(HttpClient client, string url)
    {
        using var response = await SendAsync(client, Webhooks, new { url });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static async Task<JsonElement> ListedAsync(HttpClient client, Guid id) =>
        (await client.GetFromJsonAsync<JsonElement>(Webhooks)).EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == id);

    private static async Task Accepted(HttpResponseMessage response, HttpStatusCode status)
    {
        using (response) Assert.True(status == response.StatusCode,
            $"{response.RequestMessage!.RequestUri!.AbsolutePath}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    private static async Task Refused(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync();
            var expected = $"{(int)status} {{\"code\":\"{code}\"}}";
            Assert.True(expected == $"{(int)response.StatusCode} {text}",
                $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri!.AbsolutePath}: expected {expected}, got {(int)response.StatusCode} {text}");
        }
    }
}
