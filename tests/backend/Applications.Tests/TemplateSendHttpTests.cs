using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Templates;
using Rystem.CommunicationServices.Domains;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>The template form of the public send request, over the real restricted database roles.</summary>
public sealed partial class TemplateSendHttpTests : PostgresHostFixture, IAsyncLifetime
{
    private const string Messages = "/api/email/messages";
    private const string News = "news@mail.test", Billing = "billing@mail.test";
    private const string Unavailable = """{"code":"template_unavailable"}""";
    private readonly string password = Guid.NewGuid().ToString("N");
    private readonly List<string> roles = [];
    private readonly MembershipActor actor = new(Guid.NewGuid(), Guid.NewGuid(), 0);
    private readonly MembershipActor foreign = new(Guid.NewGuid(), Guid.NewGuid(), 0);
    private readonly Capture logs = new();
    private Dictionary<string, string?> settings = null!;
    private WebApplicationFactory<Program> host = null!;
    private HttpClient client = null!;
    private TemplateService templates = null!;
    private PostgresApiKeyStore keys = null!;
    private string inlineRole = "", templateRole = "", secretA = "", secretB = "";
    private Guid keyA, keyB, news, billing;
    private Interleaved interleaved = null!;

    private static CancellationToken Ct => CancellationToken.None;

    public new async Task InitializeAsync()
    {
        await base.InitializeAsync();
        using (var initialized = Client())
            Assert.Equal(HttpStatusCode.OK, (await initialized.GetAsync("/api/health")).StatusCode);
        var domain = Guid.NewGuid();
        await Execute($"""
            INSERT INTO tenants(id,name) VALUES ('{actor.TenantId}','Sending'),('{foreign.TenantId}','Other');
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version) VALUES
                ('{actor.TenantId}','{actor.AdministratorId}','sending','unused',false,0),
                ('{foreign.TenantId}','{foreign.AdministratorId}','other','unused',false,0);
            INSERT INTO email_transport_configurations(tenant_id,selected_kind) VALUES ('{actor.TenantId}',1);
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{actor.TenantId}','{domain}','mail.test',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            """);
        var policy = factory.Services.GetRequiredService<DomainAdmissionPolicy>();
        var scoped = factory.Services.GetRequiredService<TenantDatabase>();
        var senders = new PostgresSenderStore(scoped, policy);
        news = (await senders.CreateAsync(actor, domain, News, Ct)).Sender!.Identity.Id;
        billing = (await senders.CreateAsync(actor, domain, Billing, Ct)).Sender!.Identity.Id;
        keys = new PostgresApiKeyStore(scoped, policy);
        (keyA, secretA) = await IssueKey("A");
        (keyB, secretB) = await IssueKey("B");
        templates = factory.Services.GetRequiredService<TemplateService>();

        var ingress = await Role("rystem_api_key_ingress_reserve(integer)");
        var authentication = await Role("rystem_api_key_auth_lookup(uuid),rystem_api_key_auth_current(uuid,uuid)");
        var send = await Role("rystem_api_key_send_snapshot(uuid,uuid,uuid), rystem_api_key_send_current(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint)");
        const string enqueue = "rystem_api_key_outbox_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],smallint,text,text,bytea), rystem_api_key_unsubscribe_base(), rystem_api_key_unsubscribe(bytea), rystem_api_key_outbox_replay(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,integer), rystem_api_key_content_refused(uuid,uuid), rystem_api_key_content_precheck(uuid,uuid,uuid,integer), rystem_api_key_upload_resolve(uuid,uuid,uuid,uuid[])";
        inlineRole = await Role(enqueue);
        templateRole = await Role(enqueue);
        await GrantTemplateFunctions(templateRole);
        var status = await Role("rystem_api_key_outbox_status(uuid,uuid,uuid), rystem_api_key_outbox_recipients(uuid,uuid,uuid), rystem_api_key_outbox_events(uuid,uuid,uuid,integer,integer)");
        settings = new()
        {
            ["EmailPublicApi:Enabled"] = "true",
            ["EmailTemplates:Enabled"] = "true",
            ["EmailOutbox:RetentionEnabled"] = "false",
            ["EmailDns:RefreshEnabled"] = "false",
            ["ConnectionStrings:PostgresApiKeyIngress"] = ingress,
            ["ConnectionStrings:PostgresApiKeyAuthentication"] = authentication,
            ["ConnectionStrings:PostgresApiKeySendAuthorization"] = send,
            ["ConnectionStrings:PostgresEmailOutbox"] = templateRole,
            ["ConnectionStrings:PostgresOutboxStatus"] = status
        };
        host = Host(settings);
        client = Client(host);
        // Creates the wrapper around the real store before a test asks for it.
        _ = host.Services.GetRequiredService<ITemplateSendStore>();
    }

    public new async Task DisposeAsync()
    {
        client?.Dispose();
        if (host is not null) await host.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        await base.DisposeAsync();
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        foreach (var role in roles)
        {
            await using var drop = new NpgsqlCommand($"DROP OWNED BY {role}; DROP ROLE {role}", db);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task A_published_template_is_rendered_once_and_stored_with_its_request_fingerprint()
    {
        var id = await Order();
        var variables = new
        {
            name = "<b>Ada</b>", order = 42, link = "https://example.test/a?b=1&c=2", items = new[] { "Tea", "Cups" }, unused = "Z9Q"
        };
        using var response = await Post(Templated(id, variables), "first", secretA);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, (int)response.StatusCode + " " + body);
        var accepted = JsonNode.Parse(body)!.AsObject();
        Assert.Equal(["duplicate", "messageId", "templateVersion"], accepted.Select(x => x.Key).Order());
        Assert.False(accepted["duplicate"]!.GetValue<bool>());
        Assert.Equal(1, accepted["templateVersion"]!.GetValue<int>());
        var message = accepted["messageId"]!.GetValue<Guid>();
        Assert.Equal(Messages + "/" + message, response.Headers.Location!.OriginalString);

        Assert.Equal("Order 42 for <b>Ada</b>", await Scalar($"SELECT subject FROM email_outbox WHERE id='{message}'"));
        var html = (string)(await Scalar($"SELECT html_body FROM email_outbox WHERE id='{message}'"))!;
        Assert.Contains("<p>Hello &lt;b&gt;Ada&lt;/b&gt;</p>", html);
        Assert.Contains("href=\"https://example.test/a?b=1&amp;c=2\"", html);
        Assert.Contains("<li>Tea</li><li>Cups</li>", html);
        Assert.DoesNotContain("<b>", html);
        var text = (string)(await Scalar($"SELECT text_body FROM email_outbox WHERE id='{message}'"))!;
        Assert.Contains("Hello <b>Ada</b>", text);
        Assert.Equal(id, await Scalar($"SELECT template_id FROM email_outbox WHERE id='{message}'"));
        Assert.Equal(1, await Scalar($"SELECT template_version FROM email_outbox WHERE id='{message}'"));
        Assert.Equal("", await Scalar($"SELECT template_locale FROM email_outbox WHERE id='{message}'"));
        Assert.Equal(32, await Scalar($"SELECT octet_length(request_fingerprint) FROM email_outbox WHERE id='{message}'"));
        // The content fingerprint keeps its meaning, so the worker's integrity check is unchanged.
        var stored = EmailSubmission.TryCreate(news, News, ["ada@example.org"], "Order 42 for <b>Ada</b>", text, html, "first")!;
        Assert.Equal(stored.CopyFingerprint(), await Scalar($"SELECT fingerprint FROM email_outbox WHERE id='{message}'"));
        // Variables are never persisted.
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM email_outbox o WHERE row_to_json(o)::text LIKE '%Z9Q%'"));
    }

    [Fact]
    public async Task Variables_that_cannot_be_rendered_are_named_and_nothing_is_enqueued()
    {
        var id = await Order();
        var flag = await Published("Flag", "Subject", null, "{{#if flag}}x{{/if}}");
        var title = await Published("Title", "{{title}}", null, "Body");
        var good = new Dictionary<string, object?>
        {
            ["name"] = "Ada", ["order"] = 1, ["link"] = "https://example.test/", ["items"] = new[] { "Tea" }
        };
        Dictionary<string, object?> With(string name, object? value) => new(good) { [name] = value };
        Dictionary<string, object?> Without(string name)
        {
            var copy = new Dictionary<string, object?>(good);
            copy.Remove(name);
            return copy;
        }
        string Named(string code, string variable) => $$"""{"code":"{{code}}","variable":"{{variable}}"}""";
        string Coded(string code) => $$"""{"code":"{{code}}"}""";

        var cases = new (string Case, Guid Template, object Variables, string Expected)[]
        {
            ("missing", id, Without("name"), Named("missing_template_variable", "name")),
            ("null", id, With("order", null), Named("missing_template_variable", "order")),
            ("no list", id, Without("items"), Named("missing_template_variable", "items")),
            ("header injection", id, With("name", "a\r\nBcc: x@example.org"), Named("invalid_template_variable", "name")),
            ("bidirectional", id, With("name", "a\u202eb"), Named("invalid_template_variable", "name")),
            ("script url", id, With("link", "javascript:alert(1)"), Named("invalid_template_variable", "link")),
            ("object", id, With("name", new { a = 1 }), Named("invalid_template_variable", "name")),
            ("not a list", id, With("items", "Tea"), Named("invalid_template_variable", "items")),
            ("array", id, new[] { 1 }, Coded("invalid_template_variables")),
            ("string", id, "name", Coded("invalid_template_variables")),
            ("fraction", id, With("order", 1.5), Coded("invalid_template_variables")),
            ("system value", id, With("@unsubscribeUrl", "https://evil.test/"), Coded("invalid_template_variables")),
            ("deep", id, With("x", new { a = new { b = new { c = new { d = 1 } } } }), Coded("invalid_template_variables")),
            ("long string", id, With("name", new string('a', 8193)), Coded("invalid_template_variables")),
            ("long subject", id, With("name", new string('a', 300)), Coded("invalid_rendered_subject")),
            ("blank subject", title, new { title = "  " }, Coded("invalid_rendered_subject")),
            ("large", id, With("items", new[] { new string('&', 8000) }), Coded("template_rendered_too_large")),
            ("empty", flag, new { flag = false }, Coded("template_rendered_empty"))
        };
        foreach (var (name, template, variables, expected) in cases)
        {
            var (status, body) = await Send(Templated(template, variables), "error", secretA);
            Assert.Equal((name, HttpStatusCode.BadRequest, expected), (name, status, body));
        }
        var duplicate = Templated(id, null).ToJsonString()[..^1] + ",\"variables\":{\"a\":1,\"a\":2}}";
        Assert.Equal((HttpStatusCode.BadRequest, Coded("invalid_template_variables")),
            await Send(duplicate, "error", secretA));
        var surrogate = Templated(id, null).ToJsonString()[..^1] + ",\"variables\":{\"name\":\"\\ud800\"}}";
        Assert.Equal((HttpStatusCode.BadRequest, Coded("invalid_template_variables")),
            await Send(surrogate, "error", secretA));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM email_outbox"));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM email_send_key_budget"));
    }

    [Fact]
    public async Task A_request_mixing_the_two_forms_is_malformed_and_authorization_comes_first()
    {
        var id = await Published("Plain", "Subject", null, "Body");
        foreach (var (name, value) in new (string, JsonNode?)[]
        {
            ("subject", "x"), ("textBody", "x"), ("htmlBody", "<p>x</p>"), ("locale", "it"),
            ("templateVersion", 0), ("templateVersion", -1),
            ("templateVersion", "1"), ("templateVersion", 1.5), ("templateId", "nope"), ("templateId", null),
            ("templateId", Guid.Empty), ("recipients", new JsonArray())
        })
        {
            var request = Templated(id, null);
            request[name] = value;
            Assert.Equal((name, HttpStatusCode.BadRequest, ""), (name, (await Send(request, "mixed", secretA)).Status,
                (await Send(request, "mixed", secretA)).Body));
        }
        foreach (var name in new[] { "variables", "templateVersion" })
        {
            var inline = Inline();
            inline[name] = name == "variables" ? new JsonObject() : 1;
            Assert.Equal((HttpStatusCode.BadRequest, ""), await Send(inline, "mixed", secretA));
        }
        var unauthorized = Templated(Guid.NewGuid(), new[] { 1 });
        unauthorized["senderId"] = Guid.NewGuid();
        Assert.Equal((HttpStatusCode.Forbidden, ""), await Send(unauthorized, "mixed", secretA));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM email_outbox"));

        var nulls = Templated(id, null);
        foreach (var name in new[] { "subject", "textBody", "htmlBody", "templateVersion", "variables" }) nulls[name] = null;
        Assert.Equal(HttpStatusCode.Accepted, (await Send(nulls, "nulls", secretA)).Status);
    }

    [Fact]
    public async Task Every_unusable_template_or_version_gets_the_same_answer()
    {
        var published = await Published("Published", "Subject", null, "Body");
        var unpublished = (await templates.CreateAsync(actor, "Unpublished", Ct)).Template!.Summary.Id;
        await templates.CreateDraftAsync(actor, unpublished, 0, null, Ct);
        var archived = await Published("Archived", "Subject", null, "Body");
        await templates.ArchiveAsync(actor, archived, await Revision(archived), Ct);
        var retired = await Published("Retired", "Subject", null, "Body");
        await PublishVersion(actor, retired, "Subject", null, "Second");
        await templates.RetireAsync(actor, retired, await Revision(retired), 1, Ct);
        var other = (await templates.CreateAsync(foreign, "Foreign", Ct)).Template!.Summary.Id;
        await PublishVersion(foreign, other, "Subject", null, "Foreign body");

        foreach (var (name, template, version) in new (string, Guid, int?)[]
        {
            ("unknown", Guid.NewGuid(), null), ("foreign", other, null), ("foreign version", other, 1),
            ("unpublished", unpublished, null), ("draft version", unpublished, 1), ("archived", archived, null),
            ("retired", retired, 1), ("unknown version", published, 2)
        })
        {
            var request = Templated(template, null);
            if (version is not null) request["templateVersion"] = version;
            Assert.Equal((name, HttpStatusCode.Forbidden, Unavailable),
                (name, (await Send(request, "unusable", secretA)).Status, (await Send(request, "unusable", secretA)).Body));
        }
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM email_outbox"));

        // An explicit older version stays usable until it is retired.
        await PublishVersion(actor, published, "Second subject", null, "Second");
        var pinned = Templated(published, null);
        pinned["templateVersion"] = 1;
        Assert.Contains("\"templateVersion\":1", (await Send(pinned, "pinned", secretA)).Body);
        Assert.Contains("\"templateVersion\":2", (await Send(Templated(published, null), "current", secretA)).Body);
    }

    [Fact]
    public async Task Restrictions_narrow_senders_and_keys_and_follow_key_rotation()
    {
        var id = await Published("Limited", "Subject", null, "Body");
        async Task Restrict(Guid[]? senders, Guid[]? allowed) => Assert.Equal(DomainStatus.Success,
            (await templates.SetUsageAsync(actor, id, await Revision(id),
                new(senders is null, senders ?? [], allowed is null, allowed ?? []), Ct)).Status);
        async Task<HttpStatusCode> From(Guid sender, string address, string secret)
        {
            var request = Templated(id, null);
            request["senderId"] = sender;
            request["from"] = address;
            var (status, body) = await Send(request, Guid.NewGuid().ToString("N"), secret);
            if (status == HttpStatusCode.Forbidden) Assert.Equal(Unavailable, body);
            return status;
        }

        await Restrict([news], null);
        Assert.Equal(HttpStatusCode.Accepted, await From(news, News, secretA));
        Assert.Equal(HttpStatusCode.Forbidden, await From(billing, Billing, secretA));
        await Restrict(null, [keyA]);
        Assert.Equal(HttpStatusCode.Accepted, await From(billing, Billing, secretA));
        Assert.Equal(HttpStatusCode.Forbidden, await From(news, News, secretB));

        // Twice, so that permission is inherited through more than one replacement.
        var first = await keys.RotateAsync(actor, keyA, 30, Ct);
        var second = await keys.RotateAsync(actor, first.Key!.Id, 30, Ct);
        Assert.Equal(HttpStatusCode.Accepted, await From(news, News, second.Credential!.RevealOnce()!));
        Assert.Equal(HttpStatusCode.Forbidden, await From(news, News, secretB));

        // A later restriction does not touch mail already accepted.
        var before = await Scalar("SELECT string_agg(id::text||state||subject,',' ORDER BY id) FROM email_outbox");
        await Restrict([], []);
        Assert.Equal(HttpStatusCode.Forbidden, await From(news, News, secretB));
        Assert.Equal(before, await Scalar("SELECT string_agg(id::text||state||subject,',' ORDER BY id) FROM email_outbox"));
    }

    [Fact]
    public async Task A_replay_returns_the_original_message_whatever_happened_to_the_template()
    {
        var id = await Published("Frozen", "First {{name}}", null, "First body {{name}}");
        var request = Templated(id, new { name = "Ada" });
        var (status, body) = await Send(request, "frozen", secretA);
        Assert.Equal(HttpStatusCode.Accepted, status);
        var message = JsonNode.Parse(body)!["messageId"]!.GetValue<Guid>();
        async Task Replay()
        {
            var (again, replay) = await Send(request, "frozen", secretA);
            Assert.Equal(HttpStatusCode.Accepted, again);
            var node = JsonNode.Parse(replay)!;
            Assert.Equal((message, true, 1), (node["messageId"]!.GetValue<Guid>(), node["duplicate"]!.GetValue<bool>(),
                node["templateVersion"]!.GetValue<int>()));
            Assert.Equal("First Ada", await Scalar($"SELECT subject FROM email_outbox WHERE id='{message}'") ?? "First Ada");
        }

        await Replay();
        await PublishVersion(actor, id, "Second {{other}}", null, "Second {{other}}");
        await Replay();
        await templates.RetireAsync(actor, id, await Revision(id), 1, Ct);
        await Replay();
        await templates.SetUsageAsync(actor, id, await Revision(id), new(false, [], false, []), Ct);
        await Replay();
        await templates.ArchiveAsync(actor, id, await Revision(id), Ct);
        await Replay();
        // After the payload is purged only the request fingerprint is left to compare.
        await Execute($"UPDATE email_outbox SET state='sent',completed_at=clock_timestamp()-interval '721 hours' WHERE id='{message}'");
        await Execute("SELECT * FROM rystem_api_key_outbox_retention()");
        Assert.Equal(true, await Scalar($"SELECT payload_purged_at IS NOT NULL AND subject IS NULL FROM email_outbox WHERE id='{message}'"));
        await Replay();
        var changed = Templated(id, new { name = "Grace" });
        Assert.Equal((HttpStatusCode.Conflict, """{"code":"idempotency_conflict"}"""), await Send(changed, "frozen", secretA));
        Assert.Equal(1L, await Scalar("SELECT count(*) FROM email_outbox"));
    }

    [Fact]
    public async Task A_used_key_with_a_different_request_is_a_conflict()
    {
        var id = await Published("Ordered", "Hi", null, "{{a}} {{b}}");
        var second = await Published("Copy", "Hi", null, "{{a}} {{b}}");
        var request = Templated(id, new JsonObject { ["a"] = "1", ["b"] = "2" });
        Assert.Equal(HttpStatusCode.Accepted, (await Send(request, "used", secretA)).Status);
        var reordered = Templated(id, new JsonObject { ["b"] = "2", ["a"] = "1" });
        Assert.Contains("\"duplicate\":true", (await Send(reordered, "used", secretA)).Body);

        JsonObject Changed(string name, JsonNode value)
        {
            var copy = request.DeepClone().AsObject();
            copy[name] = value;
            return copy;
        }
        var otherSender = Changed("senderId", billing);
        otherSender["from"] = Billing;
        var inline = Inline();
        inline["subject"] = "Hi";
        inline["textBody"] = "1 2";
        foreach (var (name, changed) in new (string, JsonObject)[]
        {
            ("variables", Changed("variables", new JsonObject { ["a"] = "1", ["b"] = "3" })),
            ("unused variable", Changed("variables", new JsonObject { ["a"] = "1", ["b"] = "2", ["c"] = 3 })),
            ("explicit version", Changed("templateVersion", 1)), ("template", Changed("templateId", second)),
            ("recipients", Changed("recipients", new JsonArray("bo@example.org"))),
            ("cc", Changed("cc", new JsonArray("cc@example.org"))), ("sender", otherSender),
            // Identical content, but an inline request.
            ("inline", inline)
        })
            Assert.Equal((name, HttpStatusCode.Conflict), (name, (await Send(changed, "used", secretA)).Status));

        Assert.Equal(HttpStatusCode.Accepted, (await Send(inline, "inline-first", secretA)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(request, "inline-first", secretA)).Status);
        Assert.Contains("\"duplicate\":true", (await Send(inline, "inline-first", secretA)).Body);
        Assert.Equal(2L, await Scalar("SELECT count(*) FROM email_outbox"));
        // Another key has its own idempotency scope.
        Assert.Contains("\"duplicate\":false", (await Send(request, "used", secretB)).Body);

        var bare = await Published("Bare", "Hi", null, "Body");
        Assert.Equal(HttpStatusCode.Accepted, (await Send(Templated(bare, null), "bare", secretA)).Status);
        Assert.Contains("\"duplicate\":true", (await Send(Templated(bare, new JsonObject()), "bare", secretA)).Body);
    }

    [Fact]
    public async Task Concurrent_first_requests_produce_one_message_even_across_a_publish()
    {
        var id = await Published("Raced", "First", null, "Body");
        var request = Templated(id, null);
        (HttpStatusCode Status, string Body) winner = default;
        interleaved.AfterRead(async () =>
        {
            await PublishVersion(actor, id, "Second", null, "Body");
            winner = await Send(request, "raced", secretA);
        });
        var loser = await Send(request, "raced", secretA);
        Assert.Equal(HttpStatusCode.Accepted, winner.Status);
        Assert.Contains("\"duplicate\":false", winner.Body);
        Assert.Equal((HttpStatusCode.Accepted, winner.Body!.Replace("\"duplicate\":false", "\"duplicate\":true")), loser);
        Assert.Contains("\"templateVersion\":2", loser.Body);
        Assert.Equal("Second", await Scalar("SELECT string_agg(subject,',') FROM email_outbox"));

        await ResetBudgets();
        var parallel = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            using var response = await Post(request, "parallel", secretA);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        }));
        Assert.Single(parallel.Select(x => x["messageId"]!.GetValue<Guid>()).Distinct());
        Assert.Single(parallel, x => !x["duplicate"]!.GetValue<bool>());
        Assert.Equal(2L, await Scalar("SELECT count(*) FROM email_outbox"));
        Assert.Equal(1L, await Scalar("SELECT count(*) FROM email_outbox WHERE idempotency_key='parallel'"));
    }

    [Theory]
    [InlineData("retire")]
    [InlineData("archive")]
    [InlineData("restrict")]
    public async Task A_template_changed_between_reading_and_enqueueing_is_checked_again(string change)
    {
        var id = await Published("Changing", "First", null, "Body");
        interleaved.AfterRead(async () =>
        {
            if (change == "retire")
            {
                await PublishVersion(actor, id, "Second", null, "Body");
                await templates.RetireAsync(actor, id, await Revision(id), 1, Ct);
            }
            else if (change == "archive") await templates.ArchiveAsync(actor, id, await Revision(id), Ct);
            else await templates.SetUsageAsync(actor, id, await Revision(id), new(true, [], false, [keyB]), Ct);
        });
        var request = Templated(id, null);
        request["templateVersion"] = 1;
        Assert.Equal((HttpStatusCode.Forbidden, Unavailable), await Send(request, "changed", secretA));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM email_outbox"));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM email_send_key_budget"));
    }

    [Fact]
    public async Task Suppression_transport_quota_and_holds_apply_to_templated_mail_unchanged()
    {
        var id = await Published("Guarded", "Subject", null, "Body");
        async Task<(HttpStatusCode, string)> Attempt(string key)
        {
            using var response = await Post(Templated(id, null), key, secretA);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }
        await ResetBudgets();
        await Execute($"INSERT INTO email_recipient_suppressions(tenant_id,address,actor_id) VALUES ('{actor.TenantId}','ada@example.org','{actor.AdministratorId}')");
        Assert.Equal((HttpStatusCode.Conflict, """{"code":"recipient_suppressed"}"""), await Attempt("suppressed"));
        await Execute("DELETE FROM email_recipient_suppressions; DELETE FROM email_transport_configurations");
        Assert.Equal((HttpStatusCode.Conflict, """{"code":"transport_not_configured"}"""), await Attempt("transport"));
        await Execute($"INSERT INTO email_transport_configurations(tenant_id,selected_kind) VALUES ('{actor.TenantId}',1); INSERT INTO email_bounce_holds(tenant_id) VALUES ('{actor.TenantId}')");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Attempt("held")).Item1);
        await Execute("DELETE FROM email_bounce_holds");
        Assert.Equal(HttpStatusCode.Accepted, (await Attempt("counted")).Item1);
        await Execute("UPDATE email_send_key_budget SET attempts=60");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Attempt("throttled")).Item1);
        // A replay does not consume quota.
        Assert.Equal(HttpStatusCode.Accepted, (await Attempt("counted")).Item1);
        Assert.Equal(1L, await Scalar("SELECT count(*) FROM email_outbox"));
    }

    [Fact]
    public async Task A_direct_send_from_a_domain_without_its_records_is_refused_with_its_code()
    {
        var id = await Published("Direct", "Subject", null, "Body");
        await Execute($"""
            UPDATE email_direct_settings SET enabled=true;
            UPDATE email_transport_configurations SET selected_kind=3 WHERE tenant_id='{actor.TenantId}';
            INSERT INTO email_transport_policies(tenant_id,allow_platform_relay,allow_tenant_relay,allow_direct,revision)
                VALUES ('{actor.TenantId}',true,true,true,1)
            """);
        var expected = (HttpStatusCode.Conflict, """{"code":"sender_domain_not_ready"}""");
        Assert.Equal(expected, await Send(Inline(), "unready-inline", secretA));
        Assert.Equal(expected, await Send(Templated(id, null), "unready-template", secretA));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM email_outbox"));
    }

    [Fact]
    public async Task With_templates_disabled_the_template_form_is_unavailable_and_inline_mail_is_unchanged()
    {
        var id = await Published("Off", "Subject", null, "Body");
        var values = new Dictionary<string, string?>(settings) { ["ConnectionStrings:PostgresEmailOutbox"] = inlineRole };
        values.Remove("EmailTemplates:Enabled");
        await using var disabled = Host(values);
        using var other = Client(disabled);
        foreach (var variables in new object[] { new { }, new[] { 1 } })
            Assert.Equal((HttpStatusCode.Forbidden, Unavailable),
                await Send(Templated(id, variables), "off", secretA, other));
        var inline = await Send(Inline(), "off", secretA, other);
        Assert.Equal(HttpStatusCode.Accepted, inline.Status);
        Assert.Equal(["duplicate", "messageId"], JsonNode.Parse(inline.Body)!.AsObject().Select(x => x.Key).Order());
    }

    [Fact]
    public async Task The_enqueue_role_must_hold_exactly_the_functions_the_setting_needs()
    {
        var runtime = factory.Services.GetRequiredService<NpgsqlDataSource>();
        var tenant = factory.Services.GetRequiredService<TenantDatabase>();
        async Task<bool> Passes(string role, bool enabled)
        {
            await using var store = new PostgresEmailOutboxStore(role, enabled);
            try
            {
                await store.ValidateAsync(runtime, tenant, Ct);
                return true;
            }
            catch (InvalidOperationException) { return false; }
        }
        Assert.Equal((true, false, false, true), (await Passes(inlineRole, false), await Passes(inlineRole, true),
            await Passes(templateRole, false), await Passes(templateRole, true)));
        // The functions are not open to any other login.
        foreach (var function in new[] { "replay", "read", "enqueue" })
            Assert.Equal(false, await Scalar($"""
                SELECT has_function_privilege('{new NpgsqlConnectionStringBuilder(inlineRole).Username}', p.oid, 'EXECUTE')
                FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                WHERE n.nspname='{schema}' AND p.proname='rystem_api_key_outbox_template_{function}'
                """));
    }

    [Fact]
    public async Task Neither_variables_nor_rendered_content_reach_the_logs()
    {
        var id = await Published("Private", "Code {{code}}", null, "Template wording Q7X {{code}}");
        Assert.Equal(HttpStatusCode.Accepted, (await Send(Templated(id, new { code = "SECRET-CODE" }), "logged", secretA)).Status);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await Send(Templated(id, new { code = "SECRET-CODE\u0007" }), "refused", secretA)).Status);
        Assert.NotEmpty(logs.Lines);
        Assert.DoesNotContain(logs.Lines, x => x.Contains("SECRET-CODE") || x.Contains("Template wording"));
    }

    private JsonObject Templated(Guid template, object? variables)
    {
        var request = Envelope();
        request["templateId"] = template;
        if (variables is not null)
            request["variables"] = variables as JsonNode is { } node ? node.DeepClone() : JsonSerializer.SerializeToNode(variables);
        return request;
    }

    private JsonObject Inline()
    {
        var request = Envelope();
        request["subject"] = "Inline";
        request["textBody"] = "Inline body";
        return request;
    }

    private JsonObject Envelope() => new()
    {
        ["senderId"] = news, ["from"] = News, ["recipients"] = new JsonArray("ada@example.org")
    };

    private Task<Guid> Order() => Published("Order", "Order {{order}} for {{name}}",
        "<p>Hello {{name}}</p><a href=\"{{link}}\">Open</a><ul>{{#each items}}<li>{{this}}</li>{{/each}}</ul>", null);

    private async Task<Guid> Published(string name, string subject, string? html, string? text)
    {
        var id = (await templates.CreateAsync(actor, name, Ct)).Template!.Summary.Id;
        await PublishVersion(actor, id, subject, html, text);
        return id;
    }

    private async Task PublishVersion(MembershipActor owner, Guid id, string subject, string? html, string? text)
    {
        var revision = (await templates.GetAsync(owner, id, Ct)).Template!.Summary.Revision;
        var draft = (await templates.CreateDraftAsync(owner, id, revision, null, Ct)).Template!;
        var number = draft.Summary.DraftVersion!.Value;
        var saved = await templates.SaveDraftAsync(owner, id, draft.Versions.Single(x => x.Number == number).Revision,
            new(subject, html, text), null, Ct);
        Assert.Equal(DomainStatus.Success, saved.Status);
        Assert.Equal(DomainStatus.Success,
            (await templates.PublishAsync(owner, id, saved.Version!.Version.Revision, Ct)).Status);
    }

    private async Task<long> Revision(Guid id) => (await templates.GetAsync(actor, id, Ct)).Template!.Summary.Revision;

    private async Task<(Guid, string)> IssueKey(string name)
    {
        var issued = await keys.IssueAsync(actor, name, 30,
            [new("email.send", GrantTarget.Sender, news), new("email.send", GrantTarget.Sender, billing)], Ct);
        return (issued.Key!.Id, issued.Credential!.RevealOnce()!);
    }

    private async Task<string> Role(string functions)
    {
        var role = "template_" + Guid.NewGuid().ToString("N");
        roles.Add(role);
        await Execute($"""
            CREATE ROLE {role} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
            GRANT USAGE ON SCHEMA {schema} TO {role};
            GRANT EXECUTE ON FUNCTION {functions} TO {role};
            """);
        return new NpgsqlConnectionStringBuilder(ScopedConnection) { Username = role, Password = password }.ConnectionString;
    }

    private Task GrantTemplateFunctions(string role) => Execute($"""
        DO $$
        DECLARE item regprocedure;
        BEGIN
            FOR item IN SELECT p.oid::regprocedure FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                WHERE n.nspname='{schema}' AND p.proname LIKE 'rystem_api_key_outbox_template_%'
            LOOP
                EXECUTE format('GRANT EXECUTE ON FUNCTION %s TO {new NpgsqlConnectionStringBuilder(role).Username}', item);
            END LOOP;
        END $$
        """);

    private WebApplicationFactory<Program> Host(Dictionary<string, string?> values) =>
        MakeFactory(null).WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(values));
            builder.ConfigureLogging(logging => logging.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
            builder.ConfigureTestServices(services => services.AddSingleton<ITemplateSendStore>(sp =>
                interleaved = new Interleaved(sp.GetRequiredService<PostgresEmailOutboxStore>())));
        });

    private Task ResetBudgets() => Execute(
        "DELETE FROM email_api_key_ingress_budget; DELETE FROM email_send_key_budget; DELETE FROM email_send_tenant_budget;");

    private async Task<HttpResponseMessage> Post(object body, string idempotency, string secret, HttpClient? target = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Messages)
        {
            Content = new StringContent(body as string ?? ((JsonObject)body).ToJsonString(), Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new("Bearer", secret);
        request.Headers.Add("Idempotency-Key", idempotency);
        return await (target ?? client).SendAsync(request);
    }

    /// <summary>Each call has a fresh request window, so limits are only met where a test sets them.</summary>
    private async Task<(HttpStatusCode Status, string Body)> Send(object body, string idempotency, string secret,
        HttpClient? target = null)
    {
        await Execute("DELETE FROM email_api_key_ingress_budget");
        using var response = await Post(body, idempotency, secret, target);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task Execute(string sql)
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<object?> Scalar(string sql)
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        var value = await command.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }

    /// <summary>Runs a change once, between reading a template and enqueueing its rendering.</summary>
    private sealed class Interleaved(ITemplateSendStore inner) : ITemplateSendStore
    {
        private Func<Task>? pending;

        public void AfterRead(Func<Task> change) => pending = change;

        public Task<TemplatedSendResult> ReplayAsync(ApiKeySendFence fence, string idempotencyKey, byte[] requestFingerprint,
            CancellationToken ct) => inner.ReplayAsync(fence, idempotencyKey, requestFingerprint, ct);

        public async Task<PublishedTemplate?> ReadAsync(ApiKeySendFence fence, Guid templateId, int? version, CancellationToken ct)
        {
            var found = await inner.ReadAsync(fence, templateId, version, ct);
            if (Interlocked.Exchange(ref pending, null) is { } change) await change();
            return found;
        }

        public Task<TemplatedSendResult> EnqueueAsync(ApiKeySendFence fence, EmailSubmission submission, Guid templateId,
            int version, byte[] requestFingerprint, CancellationToken ct) =>
            inner.EnqueueAsync(fence, submission, templateId, version, requestFingerprint, ct);

        public Task ContentRefusedAsync(ApiKeySendFence fence, CancellationToken ct) => inner.ContentRefusedAsync(fence, ct);

        public Task<SendingPrecheck?> PrecheckAsync(ApiKeySendFence fence, int recipients, CancellationToken ct) =>
            inner.PrecheckAsync(fence, recipients, ct);
    }

    private sealed class Capture : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        /// <summary>What a deployment with the default level writes.</summary>
        public ConcurrentQueue<string> Notable { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Lines.Enqueue(formatter(state, exception) + exception);
            if (logLevel >= LogLevel.Information) Notable.Enqueue(formatter(state, exception) + exception);
        }
        public void Dispose() { }
    }
}
