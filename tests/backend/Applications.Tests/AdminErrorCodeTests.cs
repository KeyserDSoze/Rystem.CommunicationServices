using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rystem.CommunicationServices.Business.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

[Collection("DKIM signing")]
public sealed class AdminErrorCodeTests : PostgresHostFixture
{
    private const string TenantInitial = "tenant-initial-secret-123";
    private const string TenantPassword = "tenant-replacement-password-123";
    private const string Organizations = "/api/admin/organizations";
    private const string Current = Organizations + "/current";
    private const string Domains = "/api/admin/email/domains";
    private const string Senders = "/api/admin/email/senders";
    private const string Groups = "/api/admin/email/sender-groups";
    private const string Keys = "/api/admin/email/api-keys";
    private const string Suppressions = "/api/admin/email/suppressions";
    private readonly Dns dns = new();

    [Fact]
    public async Task Every_admin_route_refuses_with_a_code_and_nothing_else()
    {
        await using var host = Host(dkim: true);
        using var anonymous = Client(host);
        using var platform = Client(host);
        using var tenant = Client(host);
        var routes = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(x => x.RoutePattern.RawText!.StartsWith("/api/admin/", StringComparison.Ordinal))
            .SelectMany(x => x.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Select(method =>
                (Method: new HttpMethod(method), Path: System.Text.RegularExpressions.Regex.Replace(
                    x.RoutePattern.RawText!.Replace("{number:int}", "1", StringComparison.Ordinal),
                    @"\{\w+:guid\}", Guid.NewGuid().ToString()).TrimEnd('/'))))
            .ToArray();
        Assert.True(routes.Length >= 30);
        Assert.Contains(routes, x => x.Path.StartsWith("/api/admin/email/templates/", StringComparison.Ordinal));

        // Before the initial password is replaced, only the account routes answer.
        Assert.Equal(HttpStatusCode.OK, (await Login(platform, Initial)).StatusCode);
        foreach (var route in routes.Where(x => !x.Path.StartsWith("/api/admin/auth/", StringComparison.Ordinal)))
        {
            await Refused(await Send(platform, route.Method, route.Path, "{}", await Csrf(platform)), HttpStatusCode.Forbidden, "forbidden");
            var expected = await Send(anonymous, route.Method, route.Path, "{}", await Csrf(anonymous));
            await Refused(expected, HttpStatusCode.Unauthorized, "unauthorized");
        }
        var id = await ReadyTenant(platform, tenant);
        Assert.NotEqual(Guid.Empty, id);

        static bool ForPlatform(string path) => path.StartsWith(Organizations + "/", StringComparison.Ordinal) && path.EndsWith("/active", StringComparison.Ordinal)
            || path == Organizations || path.StartsWith("/api/admin/email/delivery/", StringComparison.Ordinal)
            || path.StartsWith("/api/admin/platform/", StringComparison.Ordinal);
        foreach (var route in routes.Where(x => x.Method == HttpMethod.Post))
        {
            var client = ForPlatform(route.Path) ? platform : tenant;
            // Binding precedes the CSRF filter, so a required property has to be present.
            var body = route.Path.EndsWith("/activate", StringComparison.Ordinal) ? "{\"expectedActiveKeyId\":null}" : "{}";
            await Refused(await Send(client, route.Method, route.Path, body, null), HttpStatusCode.BadRequest, "csrf_invalid");
            await Refused(await Send(client, route.Method, route.Path, body, "not-the-token"), HttpStatusCode.BadRequest, "csrf_invalid");
        }
        // Platform routes refuse a tenant administrator.
        await Refused(await tenant.GetAsync(Organizations), HttpStatusCode.Forbidden, "forbidden");
        await Refused(await Send(tenant, HttpMethod.Post, Organizations, "{}", await Csrf(tenant)), HttpStatusCode.Forbidden, "forbidden");

        // Malformed requests to every route: whatever is refused carries only a code.
        var refused = 0;
        foreach (var route in routes.Where(x => x.Path is not ("/api/admin/auth/logout" or "/api/admin/auth/password" or "/api/admin/auth/login")))
        {
            var client = ForPlatform(route.Path) ? platform : tenant;
            foreach (var (body, type) in new[] { ("{not json", "application/json"), ("{}", "text/plain") })
            {
                using var response = await Send(client, route.Method, route.Path, body, await Csrf(client), type);
                if ((int)response.StatusCode < 400) continue;
                refused++;
                await Code(response);
            }
        }
        Assert.True(refused > 30);
        await Refused(await tenant.GetAsync("/api/admin/unknown"), HttpStatusCode.NotFound, "not_found");
        await Refused(await tenant.DeleteAsync(Domains), HttpStatusCode.MethodNotAllowed, "method_not_allowed");
        using var insecure = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://localhost") });
        await Refused(await insecure.GetAsync("/api/admin/auth/me"), HttpStatusCode.BadRequest, "invalid_request");
    }

    [Fact]
    public async Task Account_and_organization_refusals_have_specific_codes()
    {
        await using var host = Host(dkim: false);
        using var platform = Client(host);
        using var tenant = Client(host);
        using var anonymous = Client(host);
        await Refused(await Login(anonymous, "wrong-password-value"), HttpStatusCode.Unauthorized, "invalid_credentials");
        await ReadyTenant(platform, tenant);
        var platformTenant = (await platform.GetFromJsonAsync<JsonElement>("/api/admin/auth/me")).GetProperty("tenantId").GetGuid();
        var self = (await tenant.GetFromJsonAsync<JsonElement>("/api/admin/auth/me")).GetProperty("id").GetGuid();

        await Refused(await Post(tenant, "password", new { oldPassword = "wrong-password-value", newPassword = "another-long-password" },
            await Csrf(tenant)), HttpStatusCode.BadRequest, "password_rejected");
        await Refused(await Post(tenant, "password", new { oldPassword = TenantPassword, newPassword = "short" },
            await Csrf(tenant)), HttpStatusCode.BadRequest, "password_rejected");

        await Refused(await Admin(platform, Organizations, new { name = "Other", username = "admin", initialPassword = "short" }),
            HttpStatusCode.BadRequest, "password_rejected");
        await Refused(await Admin(platform, Organizations, new { name = " ", username = "admin", initialPassword = TenantInitial }),
            HttpStatusCode.BadRequest, "invalid_request");
        await Refused(await Admin(platform, Organizations + "/" + platformTenant + "/active", new { active = false }),
            HttpStatusCode.Conflict, "conflict");
        await Refused(await Admin(platform, Organizations + "/" + Guid.NewGuid() + "/active", new { active = false }),
            HttpStatusCode.NotFound, "not_found");
        await Refused(await Admin(platform, Organizations + "/" + Guid.NewGuid() + "/active", new { }),
            HttpStatusCode.BadRequest, "invalid_request");

        const string Members = Current + "/administrators";
        await Refused(await Admin(tenant, Members, new { username = "second", initialPassword = "short" }),
            HttpStatusCode.BadRequest, "password_rejected");
        await Refused(await Admin(tenant, Members, new { username = "not valid!", initialPassword = TenantInitial }),
            HttpStatusCode.BadRequest, "invalid_request");
        await Refused(await Admin(tenant, Members, new { username = "admin", initialPassword = TenantInitial }),
            HttpStatusCode.Conflict, "already_exists");
        await Refused(await Admin(tenant, Members + "/" + self + "/enabled", new { enabled = false }),
            HttpStatusCode.Conflict, "last_administrator");
        await Refused(await Admin(tenant, Members + "/" + Guid.NewGuid() + "/enabled", new { enabled = false }),
            HttpStatusCode.NotFound, "not_found");
        await Refused(await Admin(tenant, Current + "/name", new { name = " " }), HttpStatusCode.BadRequest, "invalid_request");
        await Refused(await tenant.GetAsync(Current + "/audit?limit=0"), HttpStatusCode.BadRequest, "invalid_request");

        // The domain routes for DKIM exist but are switched off on this host.
        await Refused(await tenant.GetAsync(Domains + "/" + Guid.NewGuid() + "/dkim"), HttpStatusCode.NotFound, "feature_disabled");
        foreach (var path in new[] { "/dkim", "/dkim/" + Guid.NewGuid() + "/verify", "/dkim/" + Guid.NewGuid() + "/activate",
            "/dkim/" + Guid.NewGuid() + "/revoke" })
            await Refused(await Admin(tenant, Domains + "/" + Guid.NewGuid() + path, new { expectedActiveKeyId = (Guid?)null }),
                HttpStatusCode.NotFound, "feature_disabled");

        HttpResponseMessage? throttled = null;
        for (var attempt = 0; attempt < 8 && throttled?.StatusCode != HttpStatusCode.TooManyRequests; attempt++)
            throttled = await Login(anonymous, "wrong-password-value");
        await Refused(throttled!, HttpStatusCode.TooManyRequests, "throttled");
        Assert.Equal(TimeSpan.FromSeconds(60), throttled!.Headers.RetryAfter!.Delta);
    }

    [Fact]
    public async Task Domain_sender_key_and_suppression_refusals_have_specific_codes()
    {
        await using var host = Host(dkim: true);
        using var platform = Client(host);
        using var tenant = Client(host);
        using var other = Client(host);
        var tenantId = await ReadyTenant(platform, tenant);

        await Refused(await Admin(tenant, Domains, new { name = "localhost" }), HttpStatusCode.BadRequest, "domain_not_allowed");
        var domain = await Created(await Admin(tenant, Domains, new { name = "mail.test" }));
        var domainId = domain.GetProperty("id").GetGuid();
        var domainPath = Domains + "/" + domainId;
        await Refused(await Admin(tenant, Domains, new { name = "mail.test" }), HttpStatusCode.Conflict, "already_exists");
        await Refused(await Admin(tenant, domainPath + "/verify", new { }), HttpStatusCode.UnprocessableEntity, "dns_record_missing");
        dns.Unavailable = true;
        await Refused(await Admin(tenant, domainPath + "/verify", new { }), HttpStatusCode.ServiceUnavailable, "dns_unavailable");
        dns.Unavailable = false;
        await Refused(await Admin(tenant, domainPath + "/diagnostics", new { }), HttpStatusCode.Conflict, "domain_not_verified");
        await Refused(await Admin(tenant, domainPath + "/dkim", new { }), HttpStatusCode.Conflict, "domain_not_verified");
        await Refused(await Admin(tenant, Senders, new { domainId, address = "first@mail.test" }),
            HttpStatusCode.Conflict, "domain_not_verified");
        await Refused(await Admin(tenant, Domains + "/" + Guid.NewGuid() + "/verify", new { }), HttpStatusCode.NotFound, "not_found");

        dns.Records[domain.GetProperty("txtName").GetString()!] = domain.GetProperty("txtValue").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await Admin(tenant, domainPath + "/verify", new { })).StatusCode);
        var dkim = (await Created(await Admin(tenant, domainPath + "/dkim", new { }))).GetProperty("id").GetGuid();
        await Refused(await Admin(tenant, domainPath + "/dkim/" + dkim + "/verify", new { }),
            HttpStatusCode.UnprocessableEntity, "dns_record_missing");
        await Refused(await Admin(tenant, domainPath + "/dkim/" + dkim + "/activate", new { expectedActiveKeyId = (Guid?)null }),
            HttpStatusCode.Conflict, "conflict");
        await Refused(await Admin(tenant, domainPath + "/dkim/" + Guid.NewGuid() + "/revoke", new { }),
            HttpStatusCode.NotFound, "not_found");
        await Execute($"""
            INSERT INTO email_dkim_keys(tenant_id,domain_id,id,public_key,wrapping_key_id,envelope)
            SELECT tenant_id,domain_id,gen_random_uuid(),public_key,wrapping_key_id,envelope
            FROM email_dkim_keys CROSS JOIN generate_series(1,3) WHERE id='{dkim}'
            """);
        await Refused(await Admin(tenant, domainPath + "/dkim", new { }), HttpStatusCode.Conflict, "limit_reached");

        await Refused(await Admin(tenant, Senders, new { domainId, address = "not-an-address" }),
            HttpStatusCode.BadRequest, "sender_address_invalid");
        await Refused(await Admin(tenant, Senders, new { domainId, address = "first@other.test" }),
            HttpStatusCode.Conflict, "sender_address_invalid");
        await Refused(await Admin(tenant, Senders, new { domainId, address = "first@mail.test", displayName = "Name <other>" }),
            HttpStatusCode.BadRequest, "invalid_request");
        var sender = (await Created(await Admin(tenant, Senders, new { domainId, address = "first@mail.test" }))).GetProperty("id").GetGuid();
        await Refused(await Admin(tenant, Senders, new { domainId, address = "first@mail.test" }), HttpStatusCode.Conflict, "already_exists");
        await Refused(await Admin(tenant, Senders + "/" + sender + "/display-name", new { displayName = "Name", expectedVersion = 7 }),
            HttpStatusCode.Conflict, "version_conflict");

        var group = (await Created(await Admin(tenant, Groups, new { name = "Operations" }))).GetProperty("id").GetGuid();
        var groupPath = Groups + "/" + group;
        await Refused(await Admin(tenant, Groups, new { name = "Operations" }), HttpStatusCode.Conflict, "already_exists");
        await Refused(await Admin(tenant, groupPath + "/enabled", new { enabled = false, expectedVersion = 7 }),
            HttpStatusCode.Conflict, "version_conflict");
        await Refused(await Admin(tenant, groupPath + "/members/" + sender, new { included = true, expectedVersion = 7 }),
            HttpStatusCode.Conflict, "version_conflict");
        Assert.Equal(HttpStatusCode.OK, (await Admin(tenant, groupPath + "/members/" + sender, new { included = true, expectedVersion = 0 })).StatusCode);
        await Refused(await Admin(tenant, groupPath + "/members/" + sender, new { included = true, expectedVersion = 1 }),
            HttpStatusCode.Conflict, "already_exists");
        await Execute($"""
            INSERT INTO email_sender_groups(tenant_id,id,name)
            SELECT '{tenantId}',gen_random_uuid(),'Synthetic '||n FROM generate_series(1,99) n
            """);
        await Refused(await Admin(tenant, Groups, new { name = "One more" }), HttpStatusCode.Conflict, "limit_reached");

        object Grant(Guid target) => new { action = "email.send", target = "sender", targetId = target };
        await Refused(await Admin(tenant, Keys, new { name = "Key", lifetimeDays = 0, grants = new[] { Grant(sender) } }),
            HttpStatusCode.BadRequest, "invalid_request");
        await Refused(await Admin(tenant, Keys, new { name = "Key", lifetimeDays = 30, grants = new[] { Grant(Guid.NewGuid()) } }),
            HttpStatusCode.NotFound, "not_found");
        await Refused(await Admin(tenant, Keys + "/" + Guid.NewGuid() + "/revoke", new { }), HttpStatusCode.NotFound, "not_found");
        await Execute($"""
            INSERT INTO email_api_keys(tenant_id,id,name,digest,created_at,expires_at)
            SELECT '{tenantId}',gen_random_uuid(),'Synthetic',sha256(convert_to(n::text,'UTF8')),clock_timestamp(),
                clock_timestamp()+interval '24 hours' FROM generate_series(1,100) n
            """);
        await Refused(await Admin(tenant, Keys, new { name = "Key", lifetimeDays = 30, grants = new[] { Grant(sender) } }),
            HttpStatusCode.Conflict, "limit_reached");

        await Refused(await Admin(tenant, Suppressions, new { address = "bad" }), HttpStatusCode.BadRequest, "invalid_request");
        await Refused(await Admin(tenant, Suppressions + "/release",
            new { address = "person@example.org", revision = Guid.NewGuid(), reason = "confirmed_error" }),
            HttpStatusCode.Conflict, "conflict");
        await Refused(await Admin(tenant, Suppressions + "/hold/reconcile", new { revision = Guid.NewGuid() }),
            HttpStatusCode.Conflict, "version_conflict");

        // Another organization proves the same name while the first still holds it.
        Assert.Equal(HttpStatusCode.OK, (await Login(platform, Replacement)).StatusCode);
        var otherId = await ReadyOrganization(platform, other, "Other organization");
        var claimed = await Created(await Admin(other, Domains, new { name = "mail.test" }));
        dns.Records[claimed.GetProperty("txtName").GetString()!] = claimed.GetProperty("txtValue").GetString()!;
        await Refused(await Admin(other, Domains + "/" + claimed.GetProperty("id").GetGuid() + "/verify", new { }),
            HttpStatusCode.Conflict, "domain_unavailable");
        await Execute($"""
            INSERT INTO email_domains(tenant_id,id,name,txt_value)
            SELECT '{otherId}',gen_random_uuid(),'d'||n||'.test',repeat('x',84) FROM generate_series(1,99) n
            """);
        await Refused(await Admin(other, Domains, new { name = "full.test" }), HttpStatusCode.Conflict, "limit_reached");

        Assert.Equal(HttpStatusCode.OK, (await Admin(tenant, Senders + "/" + sender + "/enabled", new { enabled = false })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Admin(tenant, domainPath + "/enabled", new { enabled = false })).StatusCode);
        await Refused(await Admin(tenant, domainPath + "/verify", new { }), HttpStatusCode.Conflict, "domain_unavailable");
        await Refused(await Admin(tenant, Senders + "/" + sender + "/enabled", new { enabled = true }),
            HttpStatusCode.Conflict, "domain_not_verified");
    }

    private WebApplicationFactory<Program> Host(bool dkim) => MakeFactory(Initial).WithWebHostBuilder(builder =>
    {
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["EmailTemplates:Enabled"] = "true", ["MailEvents:WebhooksEnabled"] = "true", ["MailEvents:SecretKeyId"] = "synthetic",
            ["MailEvents:SecretKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        }));
        if (dkim)
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EmailDkim:Enabled"] = "true", ["EmailDkim:WrappingKeyId"] = "synthetic",
                ["EmailDkim:WrappingKeyBase64"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            }));
        builder.ConfigureServices(services => services.AddSingleton<IDomainDns>(dns));
    });

    private async Task<Guid> ReadyTenant(HttpClient platform, HttpClient tenant)
    {
        Assert.Equal(HttpStatusCode.OK, (await Login(platform, Initial)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Post(platform, "password",
            new { oldPassword = Initial, newPassword = Replacement }, await Csrf(platform))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Login(platform, Replacement)).StatusCode);
        return await ReadyOrganization(platform, tenant, "Example organization");
    }

    private async Task<Guid> ReadyOrganization(HttpClient platform, HttpClient tenant, string name)
    {
        var id = (await Created(await Admin(platform, Organizations, new { name, username = "admin", initialPassword = TenantInitial })))
            .GetProperty("id").GetGuid();
        async Task SignIn(string password) => Assert.Equal(HttpStatusCode.OK,
            (await Post(tenant, "login", new { tenantId = id, username = "admin", password }, await Csrf(tenant))).StatusCode);
        await SignIn(TenantInitial);
        Assert.Equal(HttpStatusCode.NoContent, (await Post(tenant, "password",
            new { oldPassword = TenantInitial, newPassword = TenantPassword }, await Csrf(tenant))).StatusCode);
        await SignIn(TenantPassword);
        return id;
    }

    private static async Task<HttpResponseMessage> Admin(HttpClient client, string path, object payload) =>
        await Send(client, HttpMethod.Post, path, JsonSerializer.Serialize(payload), await Csrf(client));

    private static async Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, string body,
        string? csrf, string type = "application/json")
    {
        using var request = new HttpRequestMessage(method, path);
        if (method == HttpMethod.Post) request.Content = new StringContent(body, Encoding.UTF8, type);
        if (csrf is not null) request.Headers.Add("X-CSRF-TOKEN", csrf);
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> Created(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<string> Code(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(text.StartsWith('{'), $"{(int)response.StatusCode} without a code for {response.RequestMessage!.Method} {response.RequestMessage.RequestUri!.AbsolutePath}");
        var property = Assert.Single(JsonDocument.Parse(text).RootElement.EnumerateObject());
        Assert.Equal("code", property.Name);
        Assert.Matches("^[a-z_]{1,40}$", property.Value.GetString()!);
        return property.Value.GetString()!;
    }

    private static async Task Refused(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        using (response)
        {
            var route = $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri!.AbsolutePath}";
            var actual = await Code(response);
            Assert.True(status == response.StatusCode && code == actual,
                $"{route}: expected {(int)status} {code}, got {(int)response.StatusCode} {actual}");
        }
    }

    private async Task Execute(string sql)
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class Dns : IDomainDns
    {
        public Dictionary<string, string> Records { get; } = new(StringComparer.Ordinal);
        public bool Unavailable { get; set; }
        public Task<IReadOnlyList<string>?> ReadTxtAsync(string name, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>?>(Unavailable ? null : Records.TryGetValue(name, out var value) ? [value] : []);
    }
}
