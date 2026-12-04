using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class AdminHttpTests : IAsyncLifetime
{
    private const string Initial = "test-initial-secret-123456";
    private const string Replacement = "replacement-password-123";
    private readonly string schema = "test_" + Guid.NewGuid().ToString("N");
    private readonly string connection = Environment.GetEnvironmentVariable("TEST_POSTGRES")
        ?? "Host=localhost;Port=5432;Database=rystem_test;Username=rystem;Password=rystem_test";
    private WebApplicationFactory<Program> factory = null!;
    private string ScopedConnection => new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString;

    public async Task InitializeAsync()
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand($"CREATE SCHEMA {schema}", db);
        await command.ExecuteNonQueryAsync();
        factory = MakeFactory(Initial);
    }

    private WebApplicationFactory<Program> MakeFactory(string? secret) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = ScopedConnection,
                ["Administration:InitialPassword"] = secret,
                ["Administration:AllowDevelopmentDefaults"] = "false"
            }));
        });

    public async Task DisposeAsync()
    {
        if (factory is not null) await factory.DisposeAsync();
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE", db);
        await command.ExecuteNonQueryAsync();
    }

    private HttpClient Client(WebApplicationFactory<Program>? host = null) =>
        (host ?? factory).CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false
        });

    private static async Task<string> Csrf(HttpClient client)
    {
        using var response = await client.GetAsync("/api/admin/auth/csrf");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore == true);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("token").GetString()!;
    }

    private static async Task<HttpResponseMessage> Post(HttpClient client, string path, object payload, string? csrf)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/admin/auth/" + path)
        { Content = JsonContent.Create(payload) };
        if (csrf is not null) request.Headers.Add("X-CSRF-TOKEN", csrf);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> Login(HttpClient client, string password, string username = "admin") =>
        await Post(client, "login", new { username, password }, await Csrf(client));

    [Fact]
    public async Task Bootstrap_login_forced_change_and_old_sessions_revoked()
    {
        using var first = Client();
        using var second = Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await first.GetAsync("/api/admin/profile")).StatusCode);
        using var login = await Login(first, Initial);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var cookies = login.Headers.GetValues("Set-Cookie").ToArray();
        Assert.Contains(cookies, value => value.StartsWith("__Host-rystem-session=", StringComparison.Ordinal) &&
            value.Contains("secure", StringComparison.OrdinalIgnoreCase) && value.Contains("httponly", StringComparison.OrdinalIgnoreCase) &&
            value.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase));
        var state = await login.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(state.GetProperty("mustChangePassword").GetBoolean());
        Assert.False(state.TryGetProperty("passwordHash", out _));
        Assert.Equal(HttpStatusCode.Forbidden, (await first.GetAsync("/api/admin/profile")).StatusCode);
        using var login2 = await Login(second, Initial);
        Assert.Equal(HttpStatusCode.OK, login2.StatusCode);

        using var change = await Post(first, "password", new { oldPassword = Initial, newPassword = Replacement }, await Csrf(first));
        Assert.Equal(HttpStatusCode.NoContent, change.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await second.GetAsync("/api/admin/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await first.GetAsync("/api/admin/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Login(first, Initial)).StatusCode);
        using var renewed = await Login(first, Replacement);
        Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await first.GetAsync("/api/admin/profile")).StatusCode);
    }

    [Fact]
    public async Task Unsafe_requests_require_csrf_and_logout_revokes_replayed_cookie()
    {
        using var client = Client();
        using var denied = await Post(client, "login", new { username = "admin", password = Initial }, null);
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        using var loggedIn = await Login(client, Initial);
        Assert.Equal(HttpStatusCode.OK, loggedIn.StatusCode);
        var cookie = loggedIn.Headers.GetValues("Set-Cookie").Single(x => x.StartsWith("__Host-rystem-session=", StringComparison.Ordinal)).Split(';')[0];
        using var noCsrf = await Post(client, "logout", new { }, null);
        Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        using var logout = await Post(client, "logout", new { }, await Csrf(client));
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        using var replay = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
        replay.DefaultRequestHeaders.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, (await replay.GetAsync("/api/admin/auth/me")).StatusCode);
    }

    [Fact]
    public async Task Login_throttle_is_persistent_across_hosts()
    {
        using var client = Client();
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await Login(client, "incorrect", "nonexistent")).StatusCode);
        await using var other = MakeFactory(null);
        using var otherClient = Client(other);
        using var response = await Login(otherClient, Initial);
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
    }

    [Fact]
    public async Task Production_refuses_insecure_transport_and_missing_bootstrap_secret()
    {
        await using var missing = MakeFactory(null);
        Assert.ThrowsAny<Exception>(() => missing.CreateClient());
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://localhost"), AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/admin/auth/csrf")).StatusCode);
    }

    [Fact]
    public async Task Expired_session_is_rejected_and_restart_preserves_password()
    {
        using var client = Client();
        using var login = await Login(client, Initial);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        await using (var db = new NpgsqlConnection(ScopedConnection))
        {
            await db.OpenAsync();
            await using var command = new NpgsqlCommand("UPDATE admin_sessions SET expires_at = now() - interval '1 second'", db);
            await command.ExecuteNonQueryAsync();
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/admin/auth/me")).StatusCode);
        await using var other = MakeFactory(null);
        using var restarted = Client(other);
        Assert.Equal(HttpStatusCode.OK, (await Login(restarted, Initial)).StatusCode);
    }

    private const string TenantInitial = "tenant-initial-secret-123";
    private const string TenantReplacement = "tenant-replacement-password-123";

    private static async Task<HttpResponseMessage> CreateOrganization(HttpClient client, string name, string password, string? csrf)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/admin/organizations")
        { Content = JsonContent.Create(new { name, username = "admin", initialPassword = password }) };
        if (csrf is not null) request.Headers.Add("X-CSRF-TOKEN", csrf);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> TenantLogin(HttpClient client, Guid tenantId, string password) =>
        await Post(client, "login", new { tenantId, username = "admin", password }, await Csrf(client));

    private static async Task CompleteFirstAccess(HttpClient client, string initial, string replacement)
    {
        using var change = await Post(client, "password", new { oldPassword = initial, newPassword = replacement }, await Csrf(client));
        Assert.Equal(HttpStatusCode.NoContent, change.StatusCode);
    }

    private async Task<Guid> Provision(HttpClient platform, string name = "Example organization")
    {
        using var response = await CreateOrganization(platform, name, TenantInitial, await Csrf(platform));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(body.TryGetProperty("passwordHash", out _));
        Assert.False(body.TryGetProperty("initialPassword", out _));
        return body.GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task Provisioning_requires_platform_access_password_change_and_csrf()
    {
        using var platform = Client();
        using var anonymous = await CreateOrganization(platform, "Example", TenantInitial, await Csrf(platform));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var login = await Login(platform, Initial);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var before = await CreateOrganization(platform, "Example", TenantInitial, await Csrf(platform));
        Assert.Equal(HttpStatusCode.Forbidden, before.StatusCode);
        await CompleteFirstAccess(platform, Initial, Replacement);
        Assert.Equal(HttpStatusCode.OK, (await Login(platform, Replacement)).StatusCode);
        using var missing = await CreateOrganization(platform, "Example", TenantInitial, null);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using var invalid = await CreateOrganization(platform, "Example", "admin", await Csrf(platform));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var invalidName = await CreateOrganization(platform, "   ", TenantInitial, await Csrf(platform));
        Assert.Equal(HttpStatusCode.BadRequest, invalidName.StatusCode);
        Assert.NotEqual(Guid.Empty, await Provision(platform));
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM tenants", db);
        Assert.Equal(2L, (long)(await command.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Tenant_login_is_explicit_and_current_organization_cannot_be_overridden()
    {
        using var platform = Client();
        Assert.Equal(HttpStatusCode.OK, (await Login(platform, Initial)).StatusCode);
        await CompleteFirstAccess(platform, Initial, Replacement);
        Assert.Equal(HttpStatusCode.OK, (await Login(platform, Replacement)).StatusCode);
        var firstId = await Provision(platform, "First organization");
        var secondId = await Provision(platform, "Second organization");
        using var tenant = Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await TenantLogin(tenant, firstId, Replacement)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await TenantLogin(tenant, firstId, TenantInitial)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await tenant.GetAsync("/api/admin/organizations/current")).StatusCode);
        await CompleteFirstAccess(tenant, TenantInitial, TenantReplacement);
        Assert.Equal(HttpStatusCode.OK, (await TenantLogin(tenant, firstId, TenantReplacement)).StatusCode);
        tenant.DefaultRequestHeaders.Add("X-Tenant-Id", secondId.ToString());
        var current = await tenant.GetFromJsonAsync<JsonElement>("/api/admin/organizations/current?tenantId=" + secondId);
        Assert.Equal(firstId, current.GetProperty("id").GetGuid());
        Assert.Equal("First organization", current.GetProperty("name").GetString());
        using var unauthorized = await CreateOrganization(tenant, "Forbidden", TenantInitial, await Csrf(tenant));
        Assert.Equal(HttpStatusCode.Forbidden, unauthorized.StatusCode);
        using var other = Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await TenantLogin(other, secondId, TenantReplacement)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await TenantLogin(other, secondId, TenantInitial)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await TenantLogin(other, Guid.NewGuid(), TenantInitial)).StatusCode);
    }

    [Fact]
    public async Task Provisioning_persists_first_administrator_and_audit_in_one_transaction()
    {
        using var platform = Client();
        Assert.Equal(HttpStatusCode.OK, (await Login(platform, Initial)).StatusCode);
        await CompleteFirstAccess(platform, Initial, Replacement);
        using var login = await Login(platform, Replacement);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var actor = await login.Content.ReadFromJsonAsync<JsonElement>();
        var id = await Provision(platform);
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT a.username, a.must_change_password, a.is_bootstrap, a.password_hash,
                e.actor_tenant_id, e.actor_administrator_id, e.action
            FROM administrators a JOIN organization_audit e ON e.tenant_id = a.tenant_id
            WHERE a.tenant_id = @id
            """, db);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("admin", reader.GetString(0));
        Assert.True(reader.GetBoolean(1));
        Assert.False(reader.GetBoolean(2));
        Assert.NotEqual(TenantInitial, reader.GetString(3));
        Assert.Equal(actor.GetProperty("tenantId").GetGuid(), reader.GetGuid(4));
        Assert.Equal(actor.GetProperty("id").GetGuid(), reader.GetGuid(5));
        Assert.Equal("organization.created", reader.GetString(6));
        Assert.False(await reader.ReadAsync());
    }
}
