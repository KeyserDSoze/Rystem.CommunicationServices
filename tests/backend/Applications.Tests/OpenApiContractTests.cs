using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rystem.CommunicationServices.Applications.Email;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Templates;
using Rystem.CommunicationServices.Domains;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Domains.Mail;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>The published description must diverge from the hosted public API neither way.</summary>
public sealed class OpenApiContractTests : IAsyncLifetime
{
    private const string DocumentRoute = "/api/email/openapi.json";
    private const string Messages = "/api/email/messages";
    private readonly string schema = "test_" + Guid.NewGuid().ToString("N");
    private readonly string password = Guid.NewGuid().ToString("N");
    private readonly string[] roles = new[] { "ingress_", "keyauth_", "sendauth_", "enqueue_", "status_", "upload_" }
        .Select(prefix => prefix + Guid.NewGuid().ToString("N")).ToArray();
    private readonly string connection = Environment.GetEnvironmentVariable("TEST_POSTGRES")
        ?? "Host=localhost;Port=5432;Database=rystem_test;Username=rystem;Password=rystem_test";
    private string ScopedConnection => new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString;
    private WebApplicationFactory<Program> admin = null!;
    private WebApplicationFactory<Program> host = null!;
    private HttpClient client = null!;
    private Guid sender;
    private string secret = null!;
    private Guid keyId;
    private Guid template;
    private readonly string folder = Path.Combine(Path.GetTempPath(), "rystem-contract-" + Guid.NewGuid().ToString("N"));

    public async Task InitializeAsync()
    {
        await Execute($"CREATE SCHEMA {schema}", connection);
        // The first host migrates and bootstraps without the public API.
        admin = Factory([]);
        using (var initialized = Client(admin))
            Assert.Equal(HttpStatusCode.OK, (await initialized.GetAsync("/api/health")).StatusCode);
        var tenant = Guid.NewGuid();
        var administrator = Guid.NewGuid();
        var domain = Guid.NewGuid();
        await Execute($"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Synthetic contract');
            INSERT INTO email_transport_configurations(tenant_id,selected_kind) VALUES ('{tenant}',1);
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
                VALUES ('{tenant}','{administrator}','contract','unused',false,0);
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{tenant}','{domain}','mail.test',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            """);
        var policy = admin.Services.GetRequiredService<DomainAdmissionPolicy>();
        var scoped = admin.Services.GetRequiredService<TenantDatabase>();
        var actor = new MembershipActor(tenant, administrator, 0);
        sender = (await new PostgresSenderStore(scoped, policy).CreateAsync(actor, domain, "sender@mail.test", CancellationToken.None)).Sender!.Identity.Id;
        var issued = await new PostgresApiKeyStore(scoped, policy).IssueAsync(actor, "Contract", 30, [new("email.send", GrantTarget.Sender, sender)], CancellationToken.None);
        secret = issued.Credential!.RevealOnce()!;
        keyId = issued.Key!.Id;
        var templates = admin.Services.GetRequiredService<TemplateService>();
        template = (await templates.CreateAsync(actor, "Contract", CancellationToken.None)).Template!.Summary.Id;
        var draft = (await templates.CreateDraftAsync(actor, template, 0, null, CancellationToken.None)).Template!;
        var saved = await templates.SaveDraftAsync(actor, template, draft.Versions[0].Revision,
            new("Synthetic {{name}}", null, "{{#if body}}{{body}}{{body}}{{body}}{{body}}{{body}}{{/if}}"), null, CancellationToken.None);
        await templates.PublishAsync(actor, template, saved.Version!.Version.Revision, CancellationToken.None);
        var (ingress, keyauth, sendauth, enqueue, status) = (roles[0], roles[1], roles[2], roles[3], roles[4]);
        foreach (var role in roles)
            await Execute($"CREATE ROLE {role} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS; GRANT USAGE ON SCHEMA {schema} TO {role};");
        await Execute($"""
            GRANT EXECUTE ON FUNCTION rystem_api_key_ingress_reserve(integer) TO {ingress};
            GRANT EXECUTE ON FUNCTION rystem_api_key_auth_lookup(uuid),rystem_api_key_auth_current(uuid,uuid) TO {keyauth};
            GRANT EXECUTE ON FUNCTION rystem_api_key_send_snapshot(uuid,uuid,uuid),
                rystem_api_key_send_current(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint) TO {sendauth};
            GRANT EXECUTE ON FUNCTION rystem_api_key_outbox_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],smallint,text,text,bytea), rystem_api_key_unsubscribe_base(), rystem_api_key_unsubscribe(bytea), rystem_api_key_outbox_replay(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,integer), rystem_api_key_content_refused(uuid,uuid), rystem_api_key_content_precheck(uuid,uuid,uuid,integer), rystem_api_key_upload_resolve(uuid,uuid,uuid,uuid[]) TO {enqueue};
            GRANT EXECUTE ON FUNCTION rystem_api_key_outbox_status(uuid,uuid,uuid), rystem_api_key_outbox_recipients(uuid,uuid,uuid),
                rystem_api_key_outbox_events(uuid,uuid,uuid,integer,integer) TO {status};
            GRANT EXECUTE ON FUNCTION {Outbound.AttachmentLab.UploadFunctions} TO {roles[5]};
            """);
        await Execute($"""
            DO $$
            DECLARE item regprocedure;
            BEGIN
                FOR item IN SELECT p.oid::regprocedure FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname='{schema}' AND p.proname LIKE 'rystem_api_key_outbox_template_%'
                LOOP
                    EXECUTE format('GRANT EXECUTE ON FUNCTION %s TO {enqueue}', item);
                END LOOP;
            END $$
            """);
        host = PublicHost();
        client = Client(host);
    }

    public async Task DisposeAsync()
    {
        client?.Dispose();
        if (host is not null) await host.DisposeAsync();
        if (admin is not null) await admin.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        await Execute($"DROP SCHEMA IF EXISTS {schema} CASCADE", connection);
        foreach (var role in roles) await Execute($"DROP OWNED BY {role}; DROP ROLE IF EXISTS {role}", connection);
    }

    private async Task Execute(string sql, string? target = null)
    {
        await using var db = new NpgsqlConnection(target ?? ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        await command.ExecuteNonQueryAsync();
    }

    private WebApplicationFactory<Program> Factory(Dictionary<string, string?> values, Action<IServiceCollection>? services = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Postgres"] = ScopedConnection,
                    ["Administration:InitialPassword"] = "test-initial-secret-123456",
                    ["Administration:AllowDevelopmentDefaults"] = "false",
                    ["Administration:RequireMfa"] = "false"
                });
                config.AddInMemoryCollection(values);
            });
            if (services is not null) builder.ConfigureTestServices(services);
        });

    private string Role(int index) =>
        new NpgsqlConnectionStringBuilder(ScopedConnection) { Username = roles[index], Password = password }.ConnectionString;

    private Dictionary<string, string?> Attachments(int clamd, string? path = null) => new()
    {
        ["EmailAttachments:Enabled"] = "true",
        ["ContentStorage:Mode"] = "Local",
        ["ContentStorage:Local:Path"] = path ?? folder,
        ["ContentStorage:Encryption:ActiveKeyId"] = "k1",
        ["ContentStorage:Encryption:Keys:k1"] = Convert.ToBase64String(new byte[32]),
        ["ContentScanner:Clamd:Host"] = "127.0.0.1",
        ["ContentScanner:Clamd:Port"] = clamd.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["ConnectionStrings:PostgresEmailUpload"] = Role(5)
    };

    private WebApplicationFactory<Program> PublicHost(Action<IServiceCollection>? services = null,
        string? contentFilter = null, Dictionary<string, string?>? changes = null)
    {
        Dictionary<string, string?> values = new()
        {
            ["EmailPublicApi:Enabled"] = "true",
            ["EmailTemplates:Enabled"] = "true",
            ["EmailOutbox:RetentionEnabled"] = "false",
            ["EmailDns:RefreshEnabled"] = "false",
            ["ConnectionStrings:PostgresApiKeyIngress"] = Role(0),
            ["ConnectionStrings:PostgresApiKeyAuthentication"] = Role(1),
            ["ConnectionStrings:PostgresApiKeySendAuthorization"] = Role(2),
            ["ConnectionStrings:PostgresEmailOutbox"] = Role(3),
            ["ConnectionStrings:PostgresOutboxStatus"] = Role(4),
            ["ContentFilter:Rspamd:Url"] = contentFilter,
            ["ContentFilter:RefuseWhenUnavailable"] = "true"
        };
        foreach (var (key, value) in changes ?? []) values[key] = value;
        return Factory(values, services);
    }

    private static HttpClient Client(WebApplicationFactory<Program> target, string scheme = "https") =>
        target.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri(scheme + "://localhost"), AllowAutoRedirect = false
        });

    private async Task<JsonObject> Document() =>
        JsonNode.Parse(await client.GetStringAsync(DocumentRoute))!.AsObject();

    private static JsonNode Resolve(JsonObject document, JsonNode node)
    {
        while (node is JsonObject value && value["$ref"]?.GetValue<string>() is { } reference)
            node = reference[2..].Split('/').Aggregate((JsonNode)document, (current, part) => current[part]!);
        return node;
    }

    private static string[] Strings(JsonNode node) => node.AsArray().Where(x => x is not null).Select(x => x!.GetValue<string>()).Order().ToArray();

    [Fact]
    public async Task Is_served_anonymously_over_https_only_when_the_public_api_is_enabled()
    {
        using (var disabled = Client(admin))
            Assert.Equal(HttpStatusCode.NotFound, (await disabled.GetAsync(DocumentRoute)).StatusCode);
        using var response = await client.GetAsync(DocumentRoute);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.StartsWith("3.1.", JsonNode.Parse(await response.Content.ReadAsStringAsync())!["openapi"]!.GetValue<string>(), StringComparison.Ordinal);
        using var insecure = Client(host, "http");
        using var refused = await insecure.GetAsync(DocumentRoute);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Empty(await refused.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await client.PostAsync(DocumentRoute, null)).StatusCode);
    }

    [Fact]
    public async Task Lists_exactly_the_public_operations_and_no_administration()
    {
        var document = await Document();
        var hosted = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(x => x.RoutePattern.RawText!.StartsWith("/api/email", StringComparison.Ordinal))
            .SelectMany(x => x.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods
                .Select(method => method + " " + Regex.Replace(x.RoutePattern.RawText!, @"\{(\w+):\w+\}", "{$1}")))
            .Order().ToArray();
        var described = document["paths"]!.AsObject()
            .SelectMany(path => path.Value!.AsObject().Select(operation => operation.Key.ToUpperInvariant() + " " + path.Key))
            .Order().ToArray();
        Assert.Equal(hosted, described);
        Assert.DoesNotContain("/api/admin", document.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        var scheme = document["components"]!["securitySchemes"]!["apiKey"]!;
        Assert.Equal("http", scheme["type"]!.GetValue<string>());
        Assert.Equal("bearer", scheme["scheme"]!.GetValue<string>());
        Assert.NotNull(document["security"]!.AsArray().Single()!["apiKey"]);
        Assert.Empty(document["paths"]![DocumentRoute]!["get"]!["security"]!.AsArray());
    }

    private JsonObject Request() => new()
    {
        ["senderId"] = sender, ["from"] = "sender@mail.test", ["recipients"] = new JsonArray("first@example.org"),
        ["subject"] = "Synthetic subject", ["textBody"] = "Synthetic body"
    };

    private static JsonObject Custom() => new() { ["mode"] = "custom", ["mailto"] = "leave@example.com" };

    private JsonObject TemplateRequest() => new()
    {
        ["senderId"] = sender, ["from"] = "sender@mail.test", ["recipients"] = new JsonArray("first@example.org"),
        ["templateId"] = template, ["variables"] = new JsonObject { ["name"] = "Ada", ["body"] = "Synthetic body" }
    };

    // Non-ASCII stays raw UTF-8, so byte limits are probed without JSON escape inflation.
    private static readonly JsonSerializerOptions RawUtf8 = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private async Task<HttpResponseMessage> Submit(JsonObject body, string idempotency) =>
        await Send(client, HttpMethod.Post, Messages, secret, idempotency,
            new StringContent(body.ToJsonString(RawUtf8), Encoding.UTF8, "application/json"));

    private static async Task<HttpResponseMessage> Send(HttpClient target, HttpMethod method, string path,
        string? credential, string? idempotency = null, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (credential is not null) request.Headers.Authorization = new("Bearer", credential);
        if (idempotency is not null) request.Headers.Add("Idempotency-Key", idempotency);
        return await target.SendAsync(request);
    }

    // Each call gets a fresh quota window so limit probes do not throttle each other.
    private async Task<HttpStatusCode> Probe(JsonObject body)
    {
        await Execute("DELETE FROM email_api_key_ingress_budget; DELETE FROM email_send_key_budget; DELETE FROM email_send_tenant_budget; DELETE FROM email_sending_usage;");
        using var response = await Submit(body, Guid.NewGuid().ToString("N"));
        return response.StatusCode;
    }

    [Fact]
    public async Task Request_properties_and_limits_match_the_host()
    {
        var document = await Document();
        var submit = document["paths"]![Messages]!["post"]!;
        var requestBody = Resolve(document, submit["requestBody"]!);
        // One alternative for inline content and one for a template.
        var forms = Assert.IsType<JsonArray>(requestBody["content"]!["application/json"]!["schema"]!["oneOf"])
            .Select(x => Resolve(document, x!).AsObject()).ToArray();
        Assert.Equal(2, forms.Length);
        var (body, templated) = (forms[0], forms[1]);
        var properties = body["properties"]!.AsObject().ToDictionary(x => x.Key, x => Resolve(document, x.Value!).AsObject());

        var templateProperties = templated["properties"]!.AsObject().ToDictionary(x => x.Key, x => Resolve(document, x.Value!).AsObject());
        Assert.Equal(PublicEmailEndpoints.RequestProperties.Order(), properties.Keys.Union(templateProperties.Keys).Order());
        Assert.False(templated["additionalProperties"]!.GetValue<bool>());
        Assert.Equal(["from", "recipients", "senderId", "templateId"], Strings(templated["required"]!));
        Assert.Equal(1, templateProperties["templateVersion"]["minimum"]!.GetValue<int>());
        var complete = TemplateRequest();
        complete["templateVersion"] = 1;
        foreach (var name in new[] { "cc", "bcc", "replyTo" })
            complete[name] = new JsonArray(name + "@example.org");
        complete["attachments"] = new JsonArray();
        complete["unsubscribe"] = Custom();
        // The inline members are listed only as null.
        string[] inlineOnly = ["subject", "textBody", "htmlBody"];
        Assert.Equal(templateProperties.Keys.Except(inlineOnly).Order(), complete.Select(x => x.Key).Order());
        Assert.All(inlineOnly, x => Assert.Equal("null", templateProperties[x]["type"]!.GetValue<string>()));
        Assert.Equal(HttpStatusCode.Accepted, await Probe(complete));
        foreach (var (name, property) in templateProperties.Where(x => !inlineOnly.Contains(x.Key)))
        {
            var nulled = complete.DeepClone().AsObject();
            nulled[name] = null;
            var nullable = property["type"] is JsonArray types && Strings(types).Contains("null");
            // Without its variables the template misses a value it uses.
            Assert.Equal(nullable && name != "variables" ? HttpStatusCode.Accepted : HttpStatusCode.BadRequest, await Probe(nulled));
        }
        foreach (var name in inlineOnly)
        {
            var mixed = TemplateRequest();
            mixed[name] = null;
            Assert.Equal(HttpStatusCode.Accepted, await Probe(mixed));
            mixed[name] = "Mixed";
            Assert.Equal(HttpStatusCode.BadRequest, await Probe(mixed));
        }
        Assert.False(body["additionalProperties"]!.GetValue<bool>());
        Assert.Equal(UnsubscribeRequest.MaximumUrlLength, properties["unsubscribe"]["properties"]!["url"]!["maxLength"]!.GetValue<int>());
        int Value(JsonNode node, string name) => node[name]!.GetValue<int>();
        Assert.Equal(PublicEmailEndpoints.MaximumRequestBytes, Value(requestBody, "x-maxBytes"));
        Assert.Equal(EmailSubmission.MaximumRecipients, Value(body, "x-maxCombinedRecipients"));
        foreach (var list in new[] { "recipients", "cc", "bcc" })
            Assert.Equal(EmailSubmission.MaximumRecipients, Value(properties[list], "maxItems"));
        Assert.Equal(1, Value(properties["recipients"], "minItems"));
        Assert.Equal(EmailSubmission.MaximumReplyTo, Value(properties["replyTo"], "maxItems"));
        Assert.Equal(EmailSubmission.MaximumSubjectBytes, Value(properties["subject"], "x-maxUtf8Bytes"));
        foreach (var part in new[] { "textBody", "htmlBody" })
            Assert.Equal(EmailSubmission.MaximumBodyBytes, Value(properties[part], "x-maxUtf8Bytes"));
        var key = submit["parameters"]!.AsArray().Select(x => Resolve(document, x!)).Single(x => x["name"]!.GetValue<string>() == "Idempotency-Key");
        Assert.True(key["required"]!.GetValue<bool>());
        Assert.Equal(EmailSubmission.MaximumIdempotencyKeyLength, Value(key["schema"]!, "maxLength"));
        var pattern = new Regex(key["schema"]!["pattern"]!.GetValue<string>());
        for (var c = '!'; c <= '~'; c++)
            Assert.Equal(EmailSubmission.IsValidIdempotencyKey(c.ToString()), pattern.IsMatch(c.ToString()));

        // Required and optional members behave as declared.
        var required = Strings(body["required"]!);
        foreach (var name in Request().Select(x => x.Key).ToArray())
        {
            var without = Request();
            without.Remove(name);
            // textBody is one of the two alternatives, so removing the only body is refused as well.
            Assert.Equal(required.Contains(name) || name == "textBody" ? HttpStatusCode.BadRequest : HttpStatusCode.Accepted, await Probe(without));
        }
        var full = Request();
        full["htmlBody"] = "<p>Synthetic body</p>";
        full["cc"] = new JsonArray("copy@example.org");
        full["bcc"] = new JsonArray("hidden@example.org");
        full["replyTo"] = new JsonArray("replies@example.org");
        full["attachments"] = new JsonArray();
        full["unsubscribe"] = Custom();
        Assert.Equal(properties.Keys.Order(), full.Select(x => x.Key).Order());
        Assert.Equal(HttpStatusCode.Accepted, await Probe(full));
        foreach (var (name, property) in properties)
        {
            var nulled = full.DeepClone().AsObject();
            nulled[name] = null;
            var nullable = property["type"] is JsonArray types && Strings(types).Contains("null");
            Assert.Equal(nullable ? HttpStatusCode.Accepted : HttpStatusCode.BadRequest, await Probe(nulled));
        }
        var upload = document["paths"]!["/api/email/uploads"]!["post"]!;
        Assert.Equal(AttachmentDescriptor.MaximumLength, upload["requestBody"]!["x-maxBytes"]!.GetValue<long>());
        var headers = upload["parameters"]!.AsArray().Select(x => Resolve(document, x!)).ToArray();
        Assert.Equal(["Idempotency-Key", "Rystem-Content-SHA256", "Rystem-File-Name", "Rystem-From", "Rystem-Sender-Id"],
            headers.Select(x => x["name"]!.GetValue<string>()).Order(StringComparer.Ordinal));
        Assert.All(headers, x => Assert.True(x["required"]!.GetValue<bool>()));
        Assert.Equal(AttachmentDescriptor.MaximumFileNameBytes,
            Value(headers.Single(x => x["name"]!.GetValue<string>() == "Rystem-File-Name")["schema"]!, "x-maxUtf8Bytes"));

        Assert.Equal(EmailSubmission.MaximumAttachments, Value(properties["attachments"], "maxItems"));
        var attachment = Resolve(document, properties["attachments"]["items"]!);
        Assert.Equal(["uploadId"], Strings(attachment["required"]!));
        Assert.False(attachment["additionalProperties"]!.GetValue<bool>());
        foreach (var reference in new JsonNode[] { new JsonObject { ["uploadId"] = "nope" },
            new JsonObject { ["uploadId"] = Guid.NewGuid(), ["name"] = "x" }, new JsonObject() })
        {
            var bad = Request();
            bad["attachments"] = new JsonArray(reference);
            Assert.Equal(HttpStatusCode.BadRequest, await Probe(bad));
        }

        async Task Boundary(string name, Func<int, JsonNode> value, int limit)
        {
            var request = Request();
            request[name] = value(limit);
            Assert.Equal(HttpStatusCode.Accepted, await Probe(request));
            request[name] = value(limit + 1);
            Assert.Equal(HttpStatusCode.BadRequest, await Probe(request));
        }
        static JsonArray Addresses(string prefix, int count) =>
            new(Enumerable.Range(0, count).Select(i => (JsonNode)$"{prefix}{i}@example.org").ToArray());
        await Boundary("recipients", n => Addresses("to", n), EmailSubmission.MaximumRecipients);
        // The combined limit: one To address is already present.
        await Boundary("cc", n => Addresses("cc", n), EmailSubmission.MaximumRecipients - 1);
        await Boundary("bcc", n => Addresses("bcc", n), EmailSubmission.MaximumRecipients - 1);
        await Boundary("replyTo", n => Addresses("r", n), EmailSubmission.MaximumReplyTo);
        // Byte limits count UTF-8, not characters.
        static JsonNode Bytes(int n) => new string('\u00e8', n / 2) + new string('a', n % 2);
        await Boundary("subject", Bytes, EmailSubmission.MaximumSubjectBytes);
        await Boundary("textBody", Bytes, EmailSubmission.MaximumBodyBytes);
        await Boundary("htmlBody", Bytes, EmailSubmission.MaximumBodyBytes);

        await Execute("DELETE FROM email_api_key_ingress_budget; DELETE FROM email_send_key_budget; DELETE FROM email_send_tenant_budget; DELETE FROM email_sending_usage;");
        using (var longest = await Submit(Request(), new string('k', EmailSubmission.MaximumIdempotencyKeyLength)))
            Assert.Equal(HttpStatusCode.Accepted, longest.StatusCode);
        using (var tooLong = await Submit(Request(), new string('k', EmailSubmission.MaximumIdempotencyKeyLength + 1)))
            Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        var json = Request().ToJsonString();
        foreach (var (length, expected) in new[] { (PublicEmailEndpoints.MaximumRequestBytes, HttpStatusCode.Accepted),
            (PublicEmailEndpoints.MaximumRequestBytes + 1, HttpStatusCode.RequestEntityTooLarge) })
        {
            using var response = await Send(client, HttpMethod.Post, Messages, secret, "size-" + length,
                new StringContent(json.PadRight(length), Encoding.UTF8, "application/json"));
            Assert.Equal(expected, response.StatusCode);
        }
    }

    [Fact]
    public async Task Response_codes_headers_bodies_and_error_codes_match_the_host()
    {
        var document = await Document();
        var observed = new HashSet<string>();
        var errorCodes = new HashSet<string>();
        const string status = Messages + "/{id}";

        async Task<JsonNode?> Observe(string method, string path, HttpResponseMessage response, HttpStatusCode expected)
        {
            using (response)
            {
                Assert.Equal(expected, response.StatusCode);
                var code = ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture);
                observed.Add($"{method} {path} {code}");
                var described = document["paths"]![path]![method]!["responses"]![code];
                Assert.True(described is not null, $"{method} {path} {code} is not described");
                described = Resolve(document, described!);
                var headers = described["headers"]?.AsObject().Select(x => x.Key).ToArray() ?? [];
                foreach (var header in new[] { "Retry-After", "WWW-Authenticate", "Location" })
                    Assert.Equal(headers.Contains(header), response.Headers.Contains(header));
                var text = await response.Content.ReadAsStringAsync();
                // A refusal of a template request has a body; a malformed request has none.
                // A rate limit has no body; a used-up sending allowance says which and when to retry.
                if (described["content"] is not { } content || text.Length == 0 && response.StatusCode is HttpStatusCode.BadRequest
                    or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                {
                    Assert.Empty(text);
                    return null;
                }
                if (content["text/html"] is not null)
                {
                    Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
                    return null;
                }
                var value = JsonNode.Parse(text)!;
                if (path != DocumentRoute)
                {
                    var body = Resolve(document, content["application/json"]!["schema"]!);
                    if (body["oneOf"] is JsonArray alternatives)
                        body = alternatives.Select(x => Resolve(document, x!)).Single(x =>
                            Strings(x["required"]!).SequenceEqual(value.AsObject().Select(y => y.Key).Order()));
                    Assert.Equal(body["properties"]!.AsObject().Select(x => x.Key).Order(), value.AsObject().Select(x => x.Key).Order());
                    Assert.Equal(Strings(body["required"]!), value.AsObject().Select(x => x.Key).Order());
                    if (value["code"] is { } error)
                    {
                        errorCodes.Add(error.GetValue<string>());
                        Assert.Contains(error.GetValue<string>(), Strings(Resolve(document, body["properties"]!["code"]!)["enum"]!));
                    }
                }
                return value;
            }
        }
        Task<JsonNode?> Post(HttpResponseMessage response, HttpStatusCode expected) => Observe("post", Messages, response, expected);
        Task<JsonNode?> Get(HttpResponseMessage response, HttpStatusCode expected) => Observe("get", status, response, expected);
        StringContent Json(JsonObject body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var insecure = Client(host, "http");

        var accepted = await Post(await Submit(Request(), "contract"), HttpStatusCode.Accepted);
        var id = accepted!["messageId"]!.GetValue<Guid>();
        await Post(await Send(insecure, HttpMethod.Post, Messages, secret, "contract", Json(Request())), HttpStatusCode.BadRequest);
        await Post(await Send(client, HttpMethod.Post, Messages, null, "contract", Json(Request())), HttpStatusCode.Unauthorized);
        var foreign = Request();
        foreign["senderId"] = Guid.NewGuid();
        await Post(await Submit(foreign, "denied"), HttpStatusCode.Forbidden);
        await Execute("INSERT INTO marketplace_subscriptions(subscription_id,tenant_id,state) SELECT 'contract',tenant_id,'suspended' FROM administrators WHERE username='contract'");
        await Post(await Submit(Request(), "inactive"), HttpStatusCode.Forbidden);
        await Execute("DELETE FROM marketplace_subscriptions");
        // The first service is never archived through the API; here the key's service only has to answer as an archived one.
        await Execute("UPDATE organization_services SET is_default=false, archived_at=clock_timestamp()");
        await Post(await Submit(Request(), "archived"), HttpStatusCode.Forbidden);
        await Execute("UPDATE organization_services SET is_default=true, archived_at=NULL");
        var changed = Request();
        changed["subject"] = "Changed";
        await Post(await Submit(changed, "contract"), HttpStatusCode.Conflict);
        await Execute("INSERT INTO email_recipient_suppressions(tenant_id,address,actor_id) SELECT tenant_id,'blocked@example.org',id FROM administrators WHERE username='contract'");
        var blocked = Request();
        blocked["recipients"] = new JsonArray("blocked@example.org");
        await Post(await Submit(blocked, "blocked"), HttpStatusCode.Conflict);
        await Execute("DELETE FROM email_transport_configurations");
        await Post(await Submit(Request(), "unconfigured"), HttpStatusCode.Conflict);
        await Execute("""
            UPDATE email_direct_settings SET enabled=true;
            INSERT INTO email_transport_configurations(tenant_id,selected_kind) SELECT tenant_id,3 FROM administrators WHERE username='contract';
            INSERT INTO email_transport_policies(tenant_id,allow_platform_relay,allow_tenant_relay,allow_direct,revision)
                SELECT tenant_id,true,true,true,1 FROM administrators WHERE username='contract'
            """);
        await Post(await Submit(Request(), "unready"), HttpStatusCode.Conflict);
        await Execute("DELETE FROM email_transport_configurations; DELETE FROM email_transport_policies");
        await Execute("INSERT INTO email_transport_configurations(tenant_id,selected_kind) SELECT tenant_id,1 FROM administrators WHERE username='contract'");
        await Post(await Send(client, HttpMethod.Post, Messages, secret, "large",
            new StringContent(new string(' ', PublicEmailEndpoints.MaximumRequestBytes + 1), Encoding.UTF8, "application/json")), HttpStatusCode.RequestEntityTooLarge);
        await Post(await Send(client, HttpMethod.Post, Messages, secret, "media", new StringContent("{}")), HttpStatusCode.UnsupportedMediaType);
        await Execute($"UPDATE email_send_key_budget SET started_at=clock_timestamp(),attempts=60 WHERE key_id='{keyId}'");
        await Post(await Submit(Request(), "quota"), HttpStatusCode.TooManyRequests);
        await Execute("DELETE FROM email_send_key_budget; UPDATE email_sending_controls SET per_hour=1, per_day=1");
        await Post(await Submit(Request(), "allowance"), HttpStatusCode.TooManyRequests);
        var two = Request();
        two["recipients"] = new JsonArray("first@example.org", "second@example.org");
        await Post(await Submit(two, "too-many"), HttpStatusCode.UnprocessableEntity);
        await Execute("UPDATE email_sending_controls SET per_hour=NULL, per_day=NULL, paused_at=clock_timestamp(), pause_automatic=false, pause_reason='x'");
        await Post(await Submit(Request(), "paused"), HttpStatusCode.Forbidden);
        await Execute("UPDATE email_sending_controls SET paused_at=NULL, pause_automatic=NULL, pause_reason=NULL");
        await Execute("DELETE FROM email_send_key_budget; INSERT INTO email_bounce_holds(tenant_id) SELECT id FROM tenants WHERE name='Synthetic contract'");
        await Post(await Submit(Request(), "held"), HttpStatusCode.ServiceUnavailable);
        await Execute("DELETE FROM email_bounce_holds; DELETE FROM email_api_key_ingress_budget");

        await Post(await Submit(TemplateRequest(), "templated"), HttpStatusCode.Accepted);
        foreach (var variables in new JsonNode[]
        {
            new JsonArray(), new JsonObject(), new JsonObject { ["name"] = new JsonObject() },
            new JsonObject { ["name"] = "Ada", ["body"] = new string('&', 8192) },
            new JsonObject { ["name"] = "Ada" }
        })
        {
            var request = TemplateRequest();
            request["variables"] = variables;
            await Post(await Submit(request, "template-error"), HttpStatusCode.BadRequest);
        }
        var tooLong = TemplateRequest();
        tooLong["variables"]!["name"] = new string('a', 200);
        await Post(await Submit(tooLong, "template-subject"), HttpStatusCode.BadRequest);
        var unavailable = TemplateRequest();
        unavailable["templateId"] = Guid.NewGuid();
        await Post(await Submit(unavailable, "template-unavailable"), HttpStatusCode.Forbidden);
        await Execute("DELETE FROM email_api_key_ingress_budget");

        var found = await Get(await Send(client, HttpMethod.Get, Messages + "/" + id, secret), HttpStatusCode.OK);
        await Get(await Send(insecure, HttpMethod.Get, Messages + "/" + id, secret), HttpStatusCode.BadRequest);
        await Get(await Send(client, HttpMethod.Get, Messages + "/" + id, null), HttpStatusCode.Unauthorized);
        await Get(await Send(client, HttpMethod.Get, Messages + "/" + Guid.NewGuid(), secret), HttpStatusCode.NotFound);

        // Every persisted state and failure maps to a described value, and every described value is reachable.
        var statusSchema = Resolve(document, Resolve(document, document["paths"]![status]!["get"]!["responses"]!["200"]!)["content"]!["application/json"]!["schema"]!);
        var states = new HashSet<string> { found!["state"]!.GetValue<string>() };
        var failures = new HashSet<string>();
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
            await Execute($"UPDATE email_outbox SET {update} WHERE id='{id}'; DELETE FROM email_api_key_ingress_budget;");
            var value = await Get(await Send(client, HttpMethod.Get, Messages + "/" + id, secret), HttpStatusCode.OK);
            states.Add(value!["state"]!.GetValue<string>());
            if (value["failure"] is { } failure) failures.Add(failure.GetValue<string>());
        }
        Assert.Equal(Strings(Resolve(document, statusSchema["properties"]!["state"]!)["enum"]!), states.Order());
        Assert.Equal(Strings(Resolve(document, statusSchema["properties"]!["failure"]!)["enum"]!), failures.Order());

        // Per-peer admission: both operations share it.
        await Execute("UPDATE email_api_key_ingress_budget SET started_at=clock_timestamp(),attempts=30");
        await Get(await Send(client, HttpMethod.Get, Messages + "/" + id, secret), HttpStatusCode.TooManyRequests);
        await Post(await Submit(Request(), "peer"), HttpStatusCode.TooManyRequests);
        await Execute("DELETE FROM email_api_key_ingress_budget");

        // A process-wide deadline makes both operations temporarily unavailable.
        await using (var expired = PublicHost(services => services.AddSingleton(new PublicEmailRequestBudget(1, TimeSpan.FromTicks(1)))))
        {
            using var slow = Client(expired);
            await Get(await Send(slow, HttpMethod.Get, Messages + "/" + id, secret), HttpStatusCode.ServiceUnavailable);
            await Post(await Send(slow, HttpMethod.Post, Messages, secret, "slow", Json(Request())), HttpStatusCode.ServiceUnavailable);
        }

        // The content filter refuses a message, or cannot answer where that refuses.
        await using (var filter = await Mail.FakeRspamd.StartAsync())
        await using (var judged = PublicHost(contentFilter: filter.Url))
        {
            using var target = Client(judged);
            filter.Answer = Mail.FakeRspamd.Behaviour.RejectAll;
            await Post(await Send(target, HttpMethod.Post, Messages, secret, "spam", Json(Request())),
                HttpStatusCode.UnprocessableEntity);
            filter.Answer = Mail.FakeRspamd.Behaviour.Fail;
            await Post(await Send(target, HttpMethod.Post, Messages, secret, "unchecked", Json(Request())),
                HttpStatusCode.ServiceUnavailable);
        }

        var invalid = Request();
        invalid["unsubscribe"] = new JsonObject { ["mode"] = "other" };
        await Post(await Submit(invalid, "unsubscribe-invalid"), HttpStatusCode.BadRequest);
        var hosted = Request();
        hosted["unsubscribe"] = new JsonObject { ["mode"] = "hosted" };
        await Post(await Submit(hosted, "unsubscribe-unavailable"), HttpStatusCode.Conflict);
        await Execute("INSERT INTO email_unsubscribes(tenant_id,sender_address,address) SELECT tenant_id,'sender@mail.test','first@example.org' FROM administrators WHERE username='contract'");
        var left = Request();
        left["unsubscribe"] = Custom();
        await Post(await Submit(left, "unsubscribed"), HttpStatusCode.Conflict);

        const string events = status + "/events";
        var listed = Messages + "/" + id + "/events";
        await Execute("DELETE FROM email_api_key_ingress_budget");
        Task<JsonNode?> Events(HttpResponseMessage response, HttpStatusCode expected) => Observe("get", events, response, expected);
        var page = await Events(await Send(client, HttpMethod.Get, listed + "?limit=1", secret), HttpStatusCode.OK);
        await Events(await Send(client, HttpMethod.Get, listed + "?limit=0", secret), HttpStatusCode.BadRequest);
        await Events(await Send(client, HttpMethod.Get, listed, null), HttpStatusCode.Unauthorized);
        await Events(await Send(client, HttpMethod.Get, Messages + "/" + Guid.NewGuid() + "/events", secret), HttpStatusCode.NotFound);
        await Execute("UPDATE email_api_key_ingress_budget SET started_at=clock_timestamp(),attempts=30");
        await Events(await Send(client, HttpMethod.Get, listed, secret), HttpStatusCode.TooManyRequests);
        await Execute("DELETE FROM email_api_key_ingress_budget");
        await using (var expired = PublicHost(services => services.AddSingleton(new PublicEmailRequestBudget(1, TimeSpan.FromTicks(1)))))
        {
            using var slow = Client(expired);
            await Events(await Send(slow, HttpMethod.Get, listed, secret), HttpStatusCode.ServiceUnavailable);
        }

        // An event is what a webhook would carry: the described members, for a message and for a recipient.
        await Execute($"UPDATE email_outbox_recipients SET state='rejected', reply_code=550, enhanced_status='5.1.1' WHERE message_id='{id}'");
        var all = await Get(await Send(client, HttpMethod.Get, Messages + "/" + id, secret), HttpStatusCode.OK);
        var schemas = document["components"]!["schemas"]!;
        Assert.Equal(Strings(schemas["RecipientStatus"]!["required"]!), all!["recipients"]![0]!.AsObject().Select(x => x.Key).Order());
        Assert.Equal(page!["events"]![0]!.AsObject().Select(x => x.Key).Order(), Strings(schemas["MailEvent"]!["required"]!));
        var full = await Events(await Send(client, HttpMethod.Get, listed, secret), HttpStatusCode.OK);
        foreach (var item in full!["events"]!.AsArray())
        {
            var schema = item!["data"]!.AsObject().ContainsKey("recipientIndex") ? "RecipientEventData" : "MessageEventData";
            Assert.Equal(Strings(schemas[schema]!["required"]!), item["data"]!.AsObject().Select(x => x.Key).Order());
            Assert.Contains(item["type"]!.GetValue<string>(), Strings(schemas["MailEvent"]!["properties"]!["type"]!["enum"]!));
        }
        Assert.Equal(Enum.GetValues<MailEventType>().Select(MailEventTypes.Name).Order(),
            Strings(schemas["MailEvent"]!["properties"]!["type"]!["enum"]!));
        Assert.Equal(MailEventTypes.Reasons.Order(),
            Strings(schemas["RecipientEventData"]!["properties"]!["reason"]!["enum"]!));
        await Events(await Send(insecure, HttpMethod.Get, listed, secret), HttpStatusCode.BadRequest);

        // Before the unsubscribe function is taken away below, which no further host would start without.
        await ObserveUploads();

        const string unsubscribe = "/api/email/unsubscribe/{token}";
        var link = "/api/email/unsubscribe/" + new string('A', 43);
        Task<HttpResponseMessage> Click(HttpClient target, string value) => target.PostAsync(link,
            new FormUrlEncodedContent([new("List-Unsubscribe", value)]));
        await Observe("get", unsubscribe, await client.GetAsync(link), HttpStatusCode.OK);
        await Observe("get", unsubscribe, await insecure.GetAsync(link), HttpStatusCode.BadRequest);
        await Observe("post", unsubscribe, await Click(client, "One-Click"), HttpStatusCode.OK);
        await Observe("post", unsubscribe, await Click(client, "Other"), HttpStatusCode.BadRequest);
        await Observe("post", unsubscribe, await Click(client, new string('a', 5000)), HttpStatusCode.RequestEntityTooLarge);
        await Execute($"ALTER FUNCTION {schema}.rystem_api_key_unsubscribe(bytea) RENAME TO unavailable_unsubscribe");
        await Observe("post", unsubscribe, await Click(client, "One-Click"), HttpStatusCode.ServiceUnavailable);

        await Observe("get", DocumentRoute, await client.GetAsync(DocumentRoute), HttpStatusCode.OK);
        await Observe("get", DocumentRoute, await insecure.GetAsync(DocumentRoute), HttpStatusCode.BadRequest);

        // 500 answers only internal states that cannot be produced from outside.
        var described = document["paths"]!.AsObject()
            .SelectMany(path => path.Value!.AsObject().SelectMany(operation => operation.Value!["responses"]!.AsObject()
                .Where(response => response.Key != "500").Select(response => $"{operation.Key} {path.Key} {response.Key}")))
            .Order().ToArray();
        Assert.Equal(described, observed.Order());
        var codes = document["components"]!["schemas"]!.AsObject()
            .Select(x => x.Value!["properties"]?["code"]?["enum"]).OfType<JsonNode>().SelectMany(Strings).Distinct().Order();
        Assert.Equal(codes, errorCodes.Order());

        // Staged uploads: off on this host, on with storage, a scanner and their own login.
        async Task ObserveUploads()
        {
            const string uploads = "/api/email/uploads", one = uploads + "/{id}";
            var bytes = Encoding.ASCII.GetBytes("Synthetic file");
            var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            HttpRequestMessage Upload(string key, string? credential = null, string name = "file.txt", string type = "text/plain",
                string from = "sender@mail.test", string? sha256 = null, HttpContent? content = null)
            {
                var request = new HttpRequestMessage(HttpMethod.Post, uploads) { Content = content ?? new ByteArrayContent(bytes) };
                request.Content.Headers.TryAddWithoutValidation("Content-Type", type);
                if (credential != "") request.Headers.Authorization = new("Bearer", credential ?? secret);
                request.Headers.Add("Idempotency-Key", key);
                request.Headers.Add("Rystem-Sender-Id", sender.ToString());
                request.Headers.Add("Rystem-From", from);
                request.Headers.Add("Rystem-File-Name", name);
                request.Headers.Add("Rystem-Content-SHA256", sha256 ?? digest);
                return request;
            }
            async Task<JsonNode?> Posted(HttpClient target, HttpRequestMessage request, HttpStatusCode expected)
            {
                await Execute("DELETE FROM email_api_key_ingress_budget");
                using (request) return await Observe("post", uploads, await target.SendAsync(request), expected);
            }
            async Task Read(string method, HttpClient target, Guid id, HttpStatusCode expected, string? credential = null)
            {
                await Execute("DELETE FROM email_api_key_ingress_budget");
                await Observe(method, one, await Send(target, new HttpMethod(method.ToUpperInvariant()), uploads + "/" + id,
                    credential == "" ? null : secret), expected);
            }

            await Posted(client, Upload("off"), HttpStatusCode.UnprocessableEntity);
            foreach (var method in new[] { "get", "delete" })
                await Read(method, client, Guid.NewGuid(), HttpStatusCode.UnprocessableEntity);

            await using var clamd = new Mail.FakeClamd("stream: OK");
            await using var files = PublicHost(changes: Attachments(clamd.Port));
            using var target = Client(files);
            using var plain = Client(files, "http");
            var stored = await Posted(target, Upload("one"), HttpStatusCode.Created);
            var file = stored!["uploadId"]!.GetValue<Guid>();
            await Posted(target, Upload("one"), HttpStatusCode.OK);
            await Posted(plain, Upload("one"), HttpStatusCode.BadRequest);
            await Posted(target, Upload("mismatch", sha256: new string('0', 64)), HttpStatusCode.BadRequest);
            await Posted(target, Upload("anonymous", credential: ""), HttpStatusCode.Unauthorized);
            await Posted(target, Upload("foreign", from: "other@mail.test"), HttpStatusCode.Forbidden);
            await Posted(target, Upload("one", name: "other.txt"), HttpStatusCode.Conflict);
            var release = new TaskCompletionSource();
            var slow = target.SendAsync(Upload("slow", content: new Held(bytes, release.Task)));
            for (var i = 0; i < 100 && !await Receiving(); i++) await Task.Delay(50);
            await Posted(target, Upload("slow"), HttpStatusCode.Conflict);
            await Execute("UPDATE email_uploads SET state='deleted' WHERE state='receiving'");
            release.SetResult();
            await Observe("post", uploads, await slow, HttpStatusCode.Conflict);
            var chunked = Upload("chunked", content: new Held(bytes, Task.CompletedTask, known: false));
            chunked.Headers.TransferEncodingChunked = true;
            await Posted(target, chunked, HttpStatusCode.LengthRequired);
            await Posted(target, Upload("large", content: new Held(bytes, Task.CompletedTask,
                length: AttachmentDescriptor.MaximumLength + 1)), HttpStatusCode.RequestEntityTooLarge);
            await Posted(target, Upload("media", type: "message/rfc822"), HttpStatusCode.UnsupportedMediaType);
            clamd.Answer = "stream: Eicar FOUND";
            await Posted(target, Upload("infected"), HttpStatusCode.UnprocessableEntity);
            clamd.Answer = "ERROR";
            await Posted(target, Upload("unscanned"), HttpStatusCode.ServiceUnavailable);
            clamd.Answer = "stream: OK";
            await Execute("""
                INSERT INTO email_uploads(tenant_id,id,key_id,sender_id,request_sha256,media_type,length,content_sha256,
                    descriptor_sha256,envelope,state,scan_verdict,receive_until,expires_at)
                SELECT tenant_id,gen_random_uuid(),key_id,sender_id,request_sha256,media_type,length,content_sha256,
                    descriptor_sha256,envelope,state,scan_verdict,receive_until,expires_at
                    FROM email_uploads,generate_series(1,200) WHERE state='ready'
                """);
            await Posted(target, Upload("full"), HttpStatusCode.ServiceUnavailable);
            var blocked = folder + "-blocked";
            await File.WriteAllTextAsync(blocked, "not a folder");
            try
            {
                await Execute("DELETE FROM email_uploads WHERE idempotency_key IS NULL");
                await using var unwritable = PublicHost(changes: Attachments(clamd.Port, Path.Combine(blocked, "content")));
                using var failing = Client(unwritable);
                await Posted(failing, Upload("unwritable"), HttpStatusCode.ServiceUnavailable);
            }
            finally { File.Delete(blocked); }

            // Sending what was uploaded.
            async Task Attach(HttpClient through, string key, Guid upload, HttpStatusCode expected)
            {
                await Execute("DELETE FROM email_api_key_ingress_budget; DELETE FROM email_send_key_budget");
                var request = Request();
                request["attachments"] = new JsonArray(new JsonObject { ["uploadId"] = upload });
                await Post(await Send(through, HttpMethod.Post, Messages, secret, key, Json(request)), expected);
            }
            await Attach(target, "attached", file, HttpStatusCode.Accepted);
            await Attach(target, "unknown-upload", Guid.NewGuid(), HttpStatusCode.Conflict);
            await Attach(client, "attachments-off", file, HttpStatusCode.UnprocessableEntity);
            await Execute($"UPDATE email_uploads SET scan_verdict='not_scanned' WHERE id='{file}'");
            await Attach(target, "unscanned-upload", file, HttpStatusCode.Conflict);
            await Execute($"UPDATE email_uploads SET scan_verdict='clean' WHERE id='{file}'; "
                + "INSERT INTO email_attachment_policies(tenant_id,malware_scan,max_attachments,max_attachment_bytes,max_total_bytes,version) "
                + "SELECT tenant_id,'required',20,1,1,1 FROM administrators WHERE username='contract'");
            await Attach(target, "over-limit", file, HttpStatusCode.UnprocessableEntity);
            await Execute("DELETE FROM email_attachment_policies");

            await Read("get", target, file, HttpStatusCode.OK);
            foreach (var method in new[] { "get", "delete" })
            {
                await Read(method, plain, file, HttpStatusCode.BadRequest);
                await Read(method, target, file, HttpStatusCode.Unauthorized, credential: "");
                await Read(method, target, Guid.NewGuid(), HttpStatusCode.NotFound);
                await Execute("UPDATE email_api_key_ingress_budget SET started_at=clock_timestamp(),attempts=30");
                await Observe(method, one, await Send(target, new HttpMethod(method.ToUpperInvariant()), uploads + "/" + file, secret),
                    HttpStatusCode.TooManyRequests);
            }
            await Execute("UPDATE email_api_key_ingress_budget SET started_at=clock_timestamp(),attempts=30");
            using (var throttled = Upload("throttled")) await Observe("post", uploads, await target.SendAsync(throttled),
                HttpStatusCode.TooManyRequests);
            await Read("delete", target, file, HttpStatusCode.NoContent);
            // As many uploads as a key may have are still arriving.
            var arriving = new TaskCompletionSource();
            var holding = new List<Task<HttpResponseMessage>>();
            for (var i = 1; i <= PublicEmailRequestBudget.MaximumConcurrentUploadsPerKey; i++)
            {
                await Execute("DELETE FROM email_api_key_ingress_budget");
                holding.Add(target.SendAsync(Upload("holding-" + i, content: new Held(bytes, arriving.Task))));
                for (var wait = 0; wait < 100 && await Count("email_uploads WHERE state='receiving'") < i; wait++)
                    await Task.Delay(50);
            }
            await Posted(target, Upload("one-too-many"), HttpStatusCode.TooManyRequests);
            arriving.SetResult();
            foreach (var response in await Task.WhenAll(holding)) response.Dispose();
            // A file that stops arriving.
            await using (var impatient = PublicHost(services => services.AddSingleton(new PublicEmailRequestBudget(1,
                TimeSpan.FromSeconds(10), uploadPace: new(1, TimeSpan.FromMilliseconds(200)))),
                changes: Attachments(clamd.Port)))
            {
                using var waiting = Client(impatient);
                var never = new TaskCompletionSource();
                await Posted(waiting, Upload("stalled", content: new Held(bytes, never.Task)), HttpStatusCode.RequestTimeout);
                never.SetCanceled();
            }
            await using (var expired = PublicHost(services => services.AddSingleton(new PublicEmailRequestBudget(1,
                TimeSpan.FromTicks(1), uploadDuration: TimeSpan.FromTicks(1))), changes: Attachments(clamd.Port)))
            {
                using var late = Client(expired);
                await Posted(late, Upload("late"), HttpStatusCode.ServiceUnavailable);
                foreach (var method in new[] { "get", "delete" })
                    await Read(method, late, file, HttpStatusCode.ServiceUnavailable);
            }
        }

        async Task<bool> Receiving() => await Count("email_uploads WHERE state='receiving'") > 0;

        async Task<long> Count(string from)
        {
            await using var db = new NpgsqlConnection(ScopedConnection);
            await db.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT count(*) FROM " + from, db);
            return (long)(await command.ExecuteScalarAsync())!;
        }
    }

    /// <summary>A body that waits half way, or announces another length or none.</summary>
    private sealed class Held(byte[] content, Task until, bool known = true, long? length = null) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(content.AsMemory(0, 1));
            await stream.FlushAsync();
            await until;
            await stream.WriteAsync(content.AsMemory(1));
        }

        protected override bool TryComputeLength(out long computed)
        {
            computed = length ?? content.Length;
            return known;
        }
    }
}
