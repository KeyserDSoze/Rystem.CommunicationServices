using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Domains;
using Microsoft.Extensions.Logging;
using Rystem.CommunicationServices.Infrastructures.Email;
using Rystem.CommunicationServices.Domains.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed partial class TemplateAdminHttpTests : PostgresHostFixture
{
    private const string Templates = "/api/admin/email/templates";
    private const string TenantInitial = "tenant-initial-secret-123";
    private const string TenantPassword = "tenant-replacement-password-123";

    [Fact]
    public async Task Templates_are_disabled_by_default()
    {
        await using var host = Host(enabled: false);
        using var platform = Client(host);
        using var tenant = Client(host);
        await ReadyTenant(platform, tenant, "Example organization");
        using var list = await tenant.GetAsync(Templates);
        Assert.Equal(HttpStatusCode.NotFound, list.StatusCode);
        using var create = await Send(tenant, Templates, new { name = "Invoice" });
        Assert.Equal(HttpStatusCode.NotFound, create.StatusCode);
    }

    [Fact]
    public async Task Routes_require_a_ready_administrator_and_a_csrf_token()
    {
        await using var host = Host();
        using var anonymous = Client(host);
        using var fresh = Client(host);
        using var platform = Client(host);
        using var tenant = Client(host);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Templates)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Login(fresh, Initial)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await fresh.GetAsync(Templates)).StatusCode);
        await ReadyTenant(platform, tenant, "Example organization");
        Assert.Equal(HttpStatusCode.OK, (await tenant.GetAsync(Templates)).StatusCode);
        foreach (var path in new[]
        {
            "", "/{id}/draft", "/{id}/draft/save", "/{id}/draft/delete", "/{id}/draft/publish",
            "/{id}/versions/1/activate", "/{id}/versions/1/retire", "/{id}/usage", "/{id}/archive",
            "/{id}/preview", "/{id}/test-send"
        })
        {
            using var response = await tenant.PostAsync(Templates + path.Replace("{id}", Guid.NewGuid().ToString()),
                JsonContent.Create(new { name = "x", expectedRevision = 0 }));
            Assert.Equal((path, HttpStatusCode.BadRequest), (path, response.StatusCode));
            Assert.Equal("csrf_invalid", (await Json(response)).GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task A_template_is_authored_published_and_versioned_over_http()
    {
        await using var host = Host();
        using var platform = Client(host);
        using var tenant = Client(host);
        await ReadyTenant(platform, tenant, "Example organization");

        var created = await Expect(await Send(tenant, Templates, new { name = "Invoice" }), HttpStatusCode.Created);
        var path = Templates + "/" + created.GetProperty("id").GetGuid();
        Assert.Equal(JsonValueKind.Null, created.GetProperty("currentVersion").ValueKind);
        await Code(await Send(tenant, Templates, new { name = "Invoice" }), HttpStatusCode.Conflict, "already_exists");
        await Code(await Send(tenant, Templates, new { name = "" }), HttpStatusCode.BadRequest, "invalid_request");

        var draft = await Expect(await Send(tenant, path + "/draft", new { expectedRevision = 0 }), HttpStatusCode.Created);
        var revision = draft.GetProperty("versions")[0].GetProperty("revision").GetInt64();
        await Code(await Send(tenant, path + "/draft/save", new { subject = "No revision", textBody = "x" }),
            HttpStatusCode.BadRequest, "invalid_request");

        var invalid = await Expect(await Send(tenant, path + "/draft/save", new
        {
            expectedRevision = revision, subject = "Hi", htmlBody = "<p>\n<img src={{logo}}></p>"
        }), HttpStatusCode.BadRequest);
        Assert.Equal(("invalid_template", "html", 2, 10, "placeholder_unquoted_value"),
            (invalid.GetProperty("code").GetString(), invalid.GetProperty("part").GetString(),
                invalid.GetProperty("line").GetInt32(), invalid.GetProperty("column").GetInt32(),
                invalid.GetProperty("reason").GetString()));
        foreach (var sample in new object[]
        {
            new[] { 1 }, "text", new { amount = 1.5 }, new { big = 9007199254740992L },
            new { a = new { b = new { c = new { d = new { } } } } }
        })
            await Code(await Send(tenant, path + "/draft/save", new
            {
                expectedRevision = revision, subject = "Hi", textBody = "x", sampleVariables = sample
            }), HttpStatusCode.BadRequest, "invalid_template_variables");
        using (var duplicate = await Raw(tenant, path + "/draft/save",
                   $$$"""{"expectedRevision":{{{revision}}},"subject":"Hi","textBody":"x","sampleVariables":{"a":1,"a":2}}"""))
            await Code(duplicate, HttpStatusCode.BadRequest, "invalid_template_variables");

        var saved = await Expect(await Send(tenant, path + "/draft/save", new
        {
            expectedRevision = revision, subject = "Invoice {{number}}",
            htmlBody = "<p>Total {{total}}</p><img src=\"http://cdn.example.test/logo.png\" alt=\"\">",
            sampleVariables = new { number = "A-1", total = "10,00 €" }
        }), HttpStatusCode.OK);
        Assert.Equal(1, saved.GetProperty("number").GetInt32());
        Assert.Equal("draft", saved.GetProperty("state").GetString());
        Assert.Equal(["number", "total"], saved.GetProperty("variables").EnumerateArray().Select(x => x.GetString()!));
        Assert.Contains("http_link", saved.GetProperty("warnings").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("A-1", saved.GetProperty("sampleVariables").GetProperty("number").GetString());
        await Code(await Send(tenant, path + "/draft/publish", new { expectedRevision = revision }),
            HttpStatusCode.Conflict, "version_conflict");

        var published = await Expect(await Send(tenant, path + "/draft/publish",
            new { expectedRevision = saved.GetProperty("revision").GetInt64() }), HttpStatusCode.OK);
        Assert.Equal(1, published.GetProperty("currentVersion").GetInt32());
        Assert.Contains("generated_text", published.GetProperty("warnings").EnumerateArray().Select(x => x.GetString()));
        var version = await Expect(await tenant.GetAsync(path + "/versions/1"), HttpStatusCode.OK);
        Assert.True(version.GetProperty("textGenerated").GetBoolean());
        Assert.Contains("Total {{total}}", version.GetProperty("textBody").GetString());
        Assert.Equal("published", version.GetProperty("state").GetString());
        await Code(await tenant.GetAsync(path + "/versions/2"), HttpStatusCode.NotFound, "not_found");

        var second = await Expect(await Send(tenant, path + "/draft",
            new { expectedRevision = published.GetProperty("revision").GetInt64(), fromVersion = 1 }), HttpStatusCode.Created);
        var saveSecond = await Expect(await Send(tenant, path + "/draft/save", new
        {
            expectedRevision = second.GetProperty("versions")[1].GetProperty("revision").GetInt64(),
            subject = "Second", textBody = "Second"
        }), HttpStatusCode.OK);
        var both = await Expect(await Send(tenant, path + "/draft/publish",
            new { expectedRevision = saveSecond.GetProperty("revision").GetInt64() }), HttpStatusCode.OK);
        var activated = await Expect(await Send(tenant, path + "/versions/1/activate",
            new { expectedRevision = both.GetProperty("revision").GetInt64() }), HttpStatusCode.OK);
        Assert.Equal(1, activated.GetProperty("currentVersion").GetInt32());
        var retired = await Expect(await Send(tenant, path + "/versions/2/retire",
            new { expectedRevision = activated.GetProperty("revision").GetInt64() }), HttpStatusCode.OK);
        Assert.Equal("retired", retired.GetProperty("versions")[1].GetProperty("state").GetString());
        await Code(await Send(tenant, path + "/versions/1/retire",
            new { expectedRevision = retired.GetProperty("revision").GetInt64() }), HttpStatusCode.Conflict, "conflict");

        await Code(await Send(tenant, path + "/usage", new
        {
            expectedRevision = retired.GetProperty("revision").GetInt64(), allSenders = false,
            senderIds = new[] { Guid.NewGuid() }, allKeys = true, keyIds = Array.Empty<Guid>()
        }), HttpStatusCode.NotFound, "not_found");
        await Code(await Send(tenant, path + "/usage", new { expectedRevision = retired.GetProperty("revision").GetInt64() }),
            HttpStatusCode.BadRequest, "invalid_request");
        var usage = await Expect(await Send(tenant, path + "/usage", new
        {
            expectedRevision = retired.GetProperty("revision").GetInt64(), allSenders = false,
            senderIds = Array.Empty<Guid>(), allKeys = true, keyIds = Array.Empty<Guid>()
        }), HttpStatusCode.OK);
        Assert.False(usage.GetProperty("usage").GetProperty("allSenders").GetBoolean());
        var archived = await Expect(await Send(tenant, path + "/archive",
            new { expectedRevision = usage.GetProperty("revision").GetInt64() }), HttpStatusCode.OK);
        Assert.True(archived.GetProperty("archived").GetBoolean());
        var listed = await Expect(await tenant.GetAsync(Templates + "?limit=10"), HttpStatusCode.OK);
        Assert.Equal("Invoice", listed[0].GetProperty("name").GetString());
        Assert.False(listed[0].TryGetProperty("versions", out _));
        await Code(await tenant.GetAsync(Templates + "?limit=0"), HttpStatusCode.BadRequest, "invalid_request");
    }

    [Fact]
    public async Task Another_organization_gets_not_found_for_every_route()
    {
        await using var host = Host();
        using var platform = Client(host);
        using var owner = Client(host);
        using var other = Client(host);
        await ReadyTenant(platform, owner, "Owner");
        Assert.Equal(HttpStatusCode.OK, (await Login(platform, Replacement)).StatusCode);
        await ReadyOrganization(platform, other, "Other");
        var created = await Expect(await Send(owner, Templates, new { name = "Private" }), HttpStatusCode.Created);
        var path = Templates + "/" + created.GetProperty("id").GetGuid();
        await Expect(await Send(owner, path + "/draft", new { expectedRevision = 0 }), HttpStatusCode.Created);

        Assert.Empty((await Expect(await other.GetAsync(Templates), HttpStatusCode.OK)).EnumerateArray());
        await Code(await other.GetAsync(path), HttpStatusCode.NotFound, "not_found");
        await Code(await other.GetAsync(path + "/versions/1"), HttpStatusCode.NotFound, "not_found");
        foreach (var (route, body) in new (string, object)[]
        {
            ("/draft", new { expectedRevision = 1 }),
            ("/draft/save", new { expectedRevision = 1, subject = "x", textBody = "x" }),
            ("/draft/delete", new { expectedRevision = 1 }), ("/draft/publish", new { expectedRevision = 1 }),
            ("/versions/1/activate", new { expectedRevision = 1 }), ("/versions/1/retire", new { expectedRevision = 1 }),
            ("/usage", new { expectedRevision = 1, allSenders = true, senderIds = Array.Empty<Guid>(), allKeys = true, keyIds = Array.Empty<Guid>() }),
            ("/archive", new { expectedRevision = 1 })
        })
            await Code(await Send(other, path + route, body), HttpStatusCode.NotFound, "not_found");
    }

    [Fact]
    public async Task Only_saving_and_previewing_accept_a_body_above_the_global_limit()
    {
        await using var host = Host();
        using var client = Client(host);
        var limits = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Select(x => (Route: x.RoutePattern.RawText!, Limit: x.Metadata.GetMetadata<IRequestSizeLimitMetadata>()))
            .Where(x => x.Limit is not null).Select(x => (x.Route, x.Limit!.MaxRequestBodySize)).ToArray();
        Assert.Equal([(Templates + "/{id:guid}/draft/save", (long?)262_144), (Templates + "/{id:guid}/preview", (long?)262_144)],
            limits.OrderBy(x => x.Route, StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_preview_renders_a_stored_version_and_enqueues_and_logs_nothing()
    {
        var logs = new CapturedLogs();
        await using var host = Host().WithWebHostBuilder(builder => builder.ConfigureLogging(logging =>
            logging.SetMinimumLevel(LogLevel.Trace).AddProvider(logs)));
        using var platform = Client(host);
        using var tenant = Client(host);
        using var other = Client(host);
        await ReadyTenant(platform, tenant, "Example organization");
        await ReadyOrganization(platform, other, "Other organization");
        var created = await Expect(await Send(tenant, Templates, new { name = "Order" }), HttpStatusCode.Created);
        var path = Templates + "/" + created.GetProperty("id").GetGuid();
        var draft = await Expect(await Send(tenant, path + "/draft", new { expectedRevision = 0 }), HttpStatusCode.Created);
        // A draft nobody saved yet has nothing to show.
        var empty = await Expect(await Send(tenant, path + "/preview", new { version = 1 }), HttpStatusCode.BadRequest);
        Assert.Equal(("invalid_template", "empty_part"),
            (empty.GetProperty("code").GetString(), empty.GetProperty("reason").GetString()));
        var saved = await Expect(await Send(tenant, path + "/draft/save", new
        {
            expectedRevision = draft.GetProperty("versions")[0].GetProperty("revision").GetInt64(),
            subject = "Order {{number}}",
            htmlBody = "<p>Dear {{name}}</p><ul>{{#each items}}<li>{{this.title}}</li>{{/each}}</ul>" +
                "<img src=\"http://cdn.example.test/private-logo.png\" alt=\"\">"
        }), HttpStatusCode.OK);

        Assert.Equal(["items"], saved.GetProperty("lists").EnumerateArray().Select(x => x.GetString()!));
        Assert.Empty(saved.GetProperty("flags").EnumerateArray());

        var variables = new { number = 17, name = "Zelda-private <b>", items = new[] { new { title = "Book & pen" } } };
        var preview = await Expect(await Send(tenant, path + "/preview", new { version = 1, variables }), HttpStatusCode.OK);
        Assert.Equal((1, "draft", "Order 17", true),
            (preview.GetProperty("number").GetInt32(), preview.GetProperty("state").GetString(),
                preview.GetProperty("subject").GetString(), preview.GetProperty("textGenerated").GetBoolean()));
        Assert.Contains("<p>Dear Zelda-private &lt;b&gt;</p><ul><li>Book &amp; pen</li></ul>",
            preview.GetProperty("htmlBody").GetString());
        Assert.Contains("Book & pen", preview.GetProperty("textBody").GetString());
        var warnings = preview.GetProperty("warnings").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.Contains("http_link", warnings);
        Assert.Contains("generated_text", warnings);
        // Nothing is stored: the draft keeps its revision and still has no text part.
        var after = await Expect(await tenant.GetAsync(path + "/versions/1"), HttpStatusCode.OK);
        Assert.Equal(saved.GetProperty("revision").GetInt64(), after.GetProperty("revision").GetInt64());
        Assert.Equal(JsonValueKind.Null, after.GetProperty("textBody").ValueKind);

        async Task<(string?, string?)> Failure(object values)
        {
            var body = await Expect(await Send(tenant, path + "/preview", new { version = 1, variables = values }),
                HttpStatusCode.BadRequest);
            return (body.GetProperty("code").GetString(),
                body.TryGetProperty("variable", out var named) ? named.GetString() : null);
        }
        Assert.Equal(("missing_template_variable", "number"), await Failure(new { }));
        Assert.Equal(("missing_template_variable", "items"), await Failure(new { number = 1, name = "x" }));
        Assert.Equal(("invalid_template_variable", "items.title"),
            await Failure(new { number = 1, name = "x", items = new[] { new { title = true } } }));
        Assert.Equal(("invalid_template_variable", "number"),
            await Failure(new { number = "a\r\nBcc: x@example.org", name = "x", items = Array.Empty<int>() }));
        Assert.Equal(("invalid_rendered_subject", null),
            await Failure(new { number = new string('9', 250), name = "x", items = Array.Empty<int>() }));
        // Escaping makes the HTML five times longer than the values.
        Assert.Equal(("template_rendered_too_large", null), await Failure(new
        {
            number = 1, name = "x", items = Enumerable.Repeat(new { title = new string('&', 1000) }, 7)
        }));
        Assert.Equal(("invalid_template_variables", null), await Failure(new[] { 1 }));
        await Code(await Send(tenant, path + "/preview", new { variables }), HttpStatusCode.BadRequest, "invalid_request");
        await Code(await Send(tenant, path + "/preview", new { version = 2, variables }), HttpStatusCode.NotFound, "not_found");
        await Code(await Send(other, path + "/preview", new { version = 1, variables }), HttpStatusCode.NotFound, "not_found");

        await Expect(await Send(tenant, path + "/draft/publish",
            new { expectedRevision = saved.GetProperty("revision").GetInt64() }), HttpStatusCode.OK);
        var published = await Expect(await Send(tenant, path + "/preview", new { version = 1, variables }), HttpStatusCode.OK);
        Assert.Equal(("published", preview.GetProperty("htmlBody").GetString(), preview.GetProperty("textBody").GetString()),
            (published.GetProperty("state").GetString(), published.GetProperty("htmlBody").GetString(),
                published.GetProperty("textBody").GetString()));

        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        Assert.Equal(0L, await Scalar(db, "SELECT count(*) FROM email_outbox"));
        var text = logs.Text;
        Assert.DoesNotContain("Zelda-private", text);
        Assert.DoesNotContain("private-logo", text);
        Assert.DoesNotContain("Dear ", text);
    }

    [Fact]
    public async Task A_version_says_which_variables_are_lists_and_which_only_switch_blocks()
    {
        await using var host = Host();
        using var platform = Client(host);
        using var tenant = Client(host);
        await ReadyTenant(platform, tenant, "Example organization");
        var created = await Expect(await Send(tenant, Templates, new { name = "Shapes" }), HttpStatusCode.Created);
        var path = Templates + "/" + created.GetProperty("id").GetGuid();
        var draft = await Expect(await Send(tenant, path + "/draft", new { expectedRevision = 0 }), HttpStatusCode.Created);
        var saved = await Expect(await Send(tenant, path + "/draft/save", new
        {
            expectedRevision = draft.GetProperty("versions")[0].GetProperty("revision").GetInt64(),
            // "gift" only switches a block; "vip" is also written by the subject, so it needs a value.
            subject = "Hi {{vip}}",
            htmlBody = "{{#if vip}}<p>V</p>{{/if}}{{#if gift}}<p>G</p>{{/if}}{{#if buyer}}<p>{{buyer.name}}</p>{{/if}}" +
                "{{#each tags}}<i>{{this}}</i>{{/each}}"
        }), HttpStatusCode.OK);
        string[] Names(string member) => saved.GetProperty(member).EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal(["tags"], Names("lists"));
        Assert.Equal(["gift"], Names("flags"));
    }

    [Fact]
    public async Task A_test_is_sent_from_a_chosen_sender_and_every_refusal_has_a_code()
    {
        await using var host = Host();
        using var platform = Client(host);
        using var tenant = Client(host);
        await ReadyTenant(platform, tenant, "Example organization");
        var created = await Expect(await Send(tenant, Templates, new { name = "Order" }), HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        var path = Templates + "/" + id;
        var draft = await Expect(await Send(tenant, path + "/draft", new { expectedRevision = 0 }), HttpStatusCode.Created);
        await Expect(await Send(tenant, path + "/draft/save", new
        {
            expectedRevision = draft.GetProperty("versions")[0].GetProperty("revision").GetInt64(),
            subject = "Order {{number}}", textBody = "Order {{number}} is ready"
        }), HttpStatusCode.OK);
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        var organization = (Guid)(await Scalar(db, "SELECT id FROM tenants WHERE name='Example organization'"))!;
        Guid domain = Guid.NewGuid(), sender = Guid.NewGuid();
        await Execute(db, $"""
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{organization}','{domain}','mail.acme-sender.com',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            INSERT INTO email_senders(tenant_id,id,domain_id,address)
                VALUES ('{organization}','{sender}','{domain}','news@mail.acme-sender.com');
            INSERT INTO email_transport_configurations(tenant_id,selected_kind) VALUES ('{organization}',1);
            """);

        object Request(Guid? request = null, string recipient = "owner@example.org", object? variables = null,
            Guid? from = null) => new
            {
                version = 1, senderId = from ?? sender, recipient, variables = variables ?? new { number = 7 },
                requestId = request ?? Guid.NewGuid()
            };
        var requestId = Guid.NewGuid();
        var accepted = await Expect(await Send(tenant, path + "/test-send", Request(requestId)), HttpStatusCode.Accepted);
        var message = accepted.GetProperty("messageId").GetGuid();
        var detail = await Expect(await tenant.GetAsync("/api/admin/email/messages/" + message), HttpStatusCode.OK);
        Assert.Equal(("portal_test", "Order 7"),
            (detail.GetProperty("origin").GetString(), detail.GetProperty("subject").GetString()));
        var again = await Expect(await Send(tenant, path + "/test-send", Request(requestId)), HttpStatusCode.Accepted);
        Assert.Equal(message, again.GetProperty("messageId").GetGuid());
        await Code(await Send(tenant, path + "/test-send", Request(requestId, "other@example.org")),
            HttpStatusCode.Conflict, "idempotency_conflict");
        await Code(await Send(tenant, path + "/test-send", Request(recipient: "nobody")),
            HttpStatusCode.BadRequest, "recipient_invalid");
        await Code(await Send(tenant, path + "/test-send", Request(variables: new { })),
            HttpStatusCode.BadRequest, "missing_template_variable");
        await Code(await Send(tenant, path + "/test-send", Request(from: Guid.NewGuid())),
            HttpStatusCode.Conflict, "sender_not_ready");
        foreach (var incomplete in new object[]
        {
            new { senderId = sender, recipient = "a@example.org", requestId },
            new { version = 1, recipient = "a@example.org", requestId },
            new { version = 1, senderId = sender, recipient = "a@example.org" },
            new { version = 1, senderId = sender, recipient = "a@example.org", requestId = Guid.Empty }
        })
            await Code(await Send(tenant, path + "/test-send", incomplete), HttpStatusCode.BadRequest, "invalid_request");
        var template = await Expect(await tenant.GetAsync(path), HttpStatusCode.OK);
        await Expect(await Send(tenant, path + "/usage", new
        {
            expectedRevision = template.GetProperty("revision").GetInt64(), allSenders = false,
            senderIds = Array.Empty<Guid>(), allKeys = true, keyIds = Array.Empty<Guid>()
        }), HttpStatusCode.OK);
        await Code(await Send(tenant, path + "/test-send", Request()), HttpStatusCode.Conflict, "template_sender_not_allowed");
        Assert.Equal(1L, await Scalar(db, "SELECT count(*) FROM email_outbox"));
        // The sending limits and the pause answer with their own codes (015).
        var restricted = await Expect(await tenant.GetAsync(path), HttpStatusCode.OK);
        await Expect(await Send(tenant, path + "/usage", new
        {
            expectedRevision = restricted.GetProperty("revision").GetInt64(), allSenders = true,
            senderIds = Array.Empty<Guid>(), allKeys = true, keyIds = Array.Empty<Guid>()
        }), HttpStatusCode.OK);
        await Execute(db, $"UPDATE email_sending_controls SET per_hour=1, per_day=1 WHERE tenant_id='{organization}'");
        await Code(await Send(tenant, path + "/test-send", Request()), HttpStatusCode.TooManyRequests,
            "sending_limit_reached");
        await Execute(db, $"""
            UPDATE email_sending_controls SET paused_at=clock_timestamp(), pause_automatic=false, pause_reason='Synthetic'
            WHERE tenant_id='{organization}'
            """);
        await Code(await Send(tenant, path + "/test-send", Request()), HttpStatusCode.Conflict, "sending_paused");
    }

    [Fact]
    public async Task Kestrel_enforces_both_body_limits()
    {
        await using var host = MakeFactory(Initial).WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            { ["EmailTemplates:Enabled"] = "true" }));
            // The test talks plain HTTP on loopback; the TLS edge is not what is being measured.
            builder.ConfigureServices(services => services.AddSingleton<IStartupFilter, HttpsSchemeFilter>());
        });
        host.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        host.StartServer();
        var address = new Uri(host.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single());
        // Cookies are marked Secure, so they are carried by hand over the loopback connection.
        using var handler = new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { BaseAddress = address };
        var cookies = new Dictionary<string, string>(StringComparer.Ordinal);
        async Task<HttpResponseMessage> Call(HttpMethod method, string path, string? body = null)
        {
            string? token = null;
            if (method != HttpMethod.Get && path != "")
            {
                using var response = await Call(HttpMethod.Get, "/api/admin/auth/csrf");
                token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
            }
            var request = new HttpRequestMessage(method, path);
            if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            if (token is not null) request.Headers.Add("X-CSRF-TOKEN", token);
            if (cookies.Count > 0) request.Headers.Add("Cookie", string.Join("; ", cookies.Select(x => x.Key + "=" + x.Value)));
            var result = await client.SendAsync(request);
            if (result.Headers.TryGetValues("Set-Cookie", out var values))
                foreach (var value in values)
                {
                    var pair = value.Split(';')[0].Split('=', 2);
                    if (pair[1].Length == 0) cookies.Remove(pair[0]);
                    else cookies[pair[0]] = pair[1];
                }
            return result;
        }
        async Task SignIn(string password) => Assert.Equal(HttpStatusCode.OK,
            (await Call(HttpMethod.Post, "/api/admin/auth/login", JsonSerializer.Serialize(new { username = "admin", password }))).StatusCode);
        await SignIn(Initial);
        Assert.Equal(HttpStatusCode.NoContent, (await Call(HttpMethod.Post, "/api/admin/auth/password",
            JsonSerializer.Serialize(new { oldPassword = Initial, newPassword = Replacement }))).StatusCode);
        await SignIn(Replacement);
        var created = await Expect(await Call(HttpMethod.Post, Templates, "{\"name\":\"Large\"}"), HttpStatusCode.Created);
        var path = Templates + "/" + created.GetProperty("id").GetGuid();
        var draft = await Expect(await Call(HttpMethod.Post, path + "/draft", "{\"expectedRevision\":0}"), HttpStatusCode.Created);
        var revision = draft.GetProperty("versions")[0].GetProperty("revision").GetInt64();

        // About 100 KiB of request for a source within its limits: JSON escaping triples the size.
        var large = JsonSerializer.Serialize(new { expectedRevision = revision, subject = "s", textBody = new string('é', 16000) });
        Assert.InRange(Encoding.UTF8.GetByteCount(large), 64 * 1024 + 1, 256 * 1024);
        await Expect(await Call(HttpMethod.Post, path + "/draft/save", large), HttpStatusCode.OK);
        var preview = JsonSerializer.Serialize(new { version = 1, variables = new { unused = new[] { "é" } } }) +
            new string(' ', 80 * 1024);
        await Expect(await Call(HttpMethod.Post, path + "/preview", preview), HttpStatusCode.OK);
        using var otherRoute = await Call(HttpMethod.Post, path + "/usage", large);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, otherRoute.StatusCode);
        using var tooLarge = await Call(HttpMethod.Post, path + "/draft/save", new string(' ', 256 * 1024 + 1));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
    }

    [Fact]
    public async Task An_upgrade_from_schema_56_with_data_adds_the_template_tables_and_is_repeatable()
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await BuildSchemaAsync(db, 56);
        var tenant = Guid.NewGuid();
        await Execute(db, $"INSERT INTO tenants(id,name) VALUES ('{tenant}','Existing')");
        await using var source = NpgsqlDataSource.Create(ScopedConnection);
        var store = new PostgresAdministratorStore(source);
        await store.MigrateAsync();
        await store.MigrateAsync();
        Assert.Equal(PostgresAdministratorStore.SchemaVersion,
            (int)(await Scalar(db, "SELECT max(version) FROM rystem_schema_migrations"))!);
        Assert.True(PostgresAdministratorStore.SchemaVersion >= 57);
        Assert.Equal(6L, await Scalar(db, $"""
            SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
            WHERE n.nspname='{schema}' AND c.relkind='r' AND c.relrowsecurity AND c.relname LIKE 'email\_template%'
            """));
        // The new migration runs again over its own result.
        var sql = (string)typeof(PostgresAdministratorStore).Assembly
            .GetType("Rystem.CommunicationServices.Infrastructures.Administration.AdministrationMigration057", true)!
            .GetField("Sql", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;
        await Execute(db, sql.Replace("__SCHEMA__", schema, StringComparison.Ordinal));
        Assert.Equal("Existing", await Scalar(db, $"SELECT name FROM tenants WHERE id='{tenant}'"));
    }

    [Fact]
    public async Task An_upgrade_from_schema_56_keeps_accepted_mail_and_its_idempotency()
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await BuildSchemaAsync(db, 56);
        Guid tenant = Guid.NewGuid(), domain = Guid.NewGuid(), administrator = Guid.NewGuid();
        await Execute(db, $"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Sending');
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
                VALUES ('{tenant}','{administrator}','admin','unused',false,0);
            INSERT INTO email_transport_configurations(tenant_id,selected_kind) VALUES ('{tenant}',1);
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{tenant}','{domain}','mail.test',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            """);
        // Written as schema 56 had them: the stores follow the current schema only.
        var sender = Guid.NewGuid();
        await Execute(db, $"INSERT INTO email_senders(tenant_id,id,domain_id,address) VALUES ('{tenant}','{sender}','{domain}','news@mail.test')");
        var key = (await OlderSchema.IssueKeyAsync(db, tenant, administrator, sender)).Id;
        await using var source = NpgsqlDataSource.Create(ScopedConnection);
        var submit = $"""
            SELECT e.status::text || ':' || e.message_id::text FROM rystem_api_key_send_snapshot('{tenant}','{key}','{sender}') x,
                LATERAL rystem_api_key_outbox_enqueue('{tenant}','{key}','{sender}',x.domain_id,x.address,x.domain_name,
                    x.tenant_version,x.sender_version,x.domain_version,x.group_id,x.group_version,'old',sha256('content'),
                    ARRAY['ada@example.org'],'Subject','Body',NULL,1,NULL,NULL,NULL) e
            """;
        var accepted = (string)(await Scalar(db, submit))!;
        Assert.StartsWith("1:", accepted);

        var store = new PostgresAdministratorStore(source);
        await store.MigrateAsync();
        await store.MigrateAsync();
        Assert.True(PostgresAdministratorStore.SchemaVersion >= 58);
        Assert.Equal("2:" + accepted[2..], await Scalar(db, submit));
        Assert.Equal(1L, await Scalar(db, """
            SELECT count(*) FROM email_outbox WHERE subject='Subject' AND request_fingerprint IS NULL
                AND template_id IS NULL AND template_version IS NULL AND template_locale IS NULL
            """));
        // All four template columns are set together or not at all.
        await Assert.ThrowsAsync<PostgresException>(() => Execute(db, $"UPDATE email_outbox SET template_id='{Guid.NewGuid()}'"));
        var sql = (string)typeof(PostgresAdministratorStore).Assembly
            .GetType("Rystem.CommunicationServices.Infrastructures.Administration.AdministrationMigration058", true)!
            .GetField("Sql", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;
        await Execute(db, sql.Replace("__SCHEMA__", schema, StringComparison.Ordinal));
        // Replayed alone it brings back its own signature; the later migration that replaced it replays after it.
        var later = (string)typeof(PostgresAdministratorStore).Assembly
            .GetType("Rystem.CommunicationServices.Infrastructures.Administration.AdministrationMigration067", true)!
            .GetField("Sql", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;
        await Execute(db, later.Replace("__SCHEMA__", schema, StringComparison.Ordinal));
        Assert.Equal("2:" + accepted[2..], await Scalar(db, submit));
    }

    private sealed class HttpsSchemeFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((http, inner) => { http.Request.Scheme = "https"; return inner(http); });
            next(app);
        };
    }

    private static async Task Execute(NpgsqlConnection db, string sql)
    {
        await using var command = new NpgsqlCommand(sql, db);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<object?> Scalar(NpgsqlConnection db, string sql)
    {
        await using var command = new NpgsqlCommand(sql, db);
        return await command.ExecuteScalarAsync();
    }

    private WebApplicationFactory<Program> Host(bool enabled = true) => MakeFactory(Initial).WithWebHostBuilder(builder =>
    {
        if (enabled)
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            { ["EmailTemplates:Enabled"] = "true" }));
    });

    private async Task ReadyTenant(HttpClient platform, HttpClient tenant, string name)
    {
        Assert.Equal(HttpStatusCode.OK, (await Login(platform, Initial)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Post(platform, "password",
            new { oldPassword = Initial, newPassword = Replacement }, await Csrf(platform))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Login(platform, Replacement)).StatusCode);
        await ReadyOrganization(platform, tenant, name);
    }

    private async Task ReadyOrganization(HttpClient platform, HttpClient tenant, string name)
    {
        var id = (await Expect(await Send(platform, "/api/admin/organizations",
            new { name, username = "admin", initialPassword = TenantInitial }), HttpStatusCode.Created)).GetProperty("id").GetGuid();
        async Task SignIn(string password) => Assert.Equal(HttpStatusCode.OK,
            (await Post(tenant, "login", new { tenantId = id, username = "admin", password }, await Csrf(tenant))).StatusCode);
        await SignIn(TenantInitial);
        Assert.Equal(HttpStatusCode.NoContent, (await Post(tenant, "password",
            new { oldPassword = TenantInitial, newPassword = TenantPassword }, await Csrf(tenant))).StatusCode);
        await SignIn(TenantPassword);
    }

    private static async Task<HttpResponseMessage> Send(HttpClient client, string path, object body) =>
        await Raw(client, path, JsonSerializer.Serialize(body));

    private static async Task<HttpResponseMessage> Raw(HttpClient client, string path, string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-CSRF-TOKEN", await Csrf(client));
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    private static async Task<JsonElement> Expect(HttpResponseMessage response, HttpStatusCode status)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(status == response.StatusCode, $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri!.AbsolutePath}: " +
                $"expected {(int)status}, got {(int)response.StatusCode} {text}");
            return JsonDocument.Parse(text).RootElement.Clone();
        }
    }

    private static async Task Code(HttpResponseMessage response, HttpStatusCode status, string code) =>
        Assert.Equal(code, (await Expect(response, status)).GetProperty("code").GetString());
}
