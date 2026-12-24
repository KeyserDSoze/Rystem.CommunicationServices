using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Scripted name resolution: nothing here depends on the Internet.</summary>
public sealed class FakeHostResolver : IHostResolver
{
    public Dictionary<string, string[]> Records { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["localhost"] = ["127.0.0.1"],
        ["relay.lab.test"] = ["127.0.0.1"],
        ["smtp.example.com"] = ["93.184.215.14"],
        ["rebound.example.com"] = ["93.184.215.14", "10.1.2.3"]
    };

    public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<IPAddress>>(Records.TryGetValue(host, out var addresses)
            ? addresses.Select(IPAddress.Parse).ToArray() : []);
}

/// <summary>A platform administrator, a second organization and a host that can protect relay passwords.</summary>
public abstract class TransportFixture : PostgresHostFixture
{
    protected const string Transport = "/api/admin/email/transport";
    protected const string Delivery = "/api/admin/email/delivery";
    protected const string PlatformRelay = Delivery + "/platform-relay";
    protected const string TenantPassword = "tenant-replacement-password-1";
    protected static readonly string CredentialKey = Convert.ToBase64String(Enumerable.Range(64, 32).Select(x => (byte)x).ToArray());
    internal readonly FakeHostResolver resolver = new();

    protected WebApplicationFactory<Program> Host(Dictionary<string, string?>? changes = null, SmtpAdditionalTrust? trust = null) =>
        MakeFactory(Initial).WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IHostResolver>(resolver);
                if (trust is not null) services.AddSingleton(trust);
            });
            var settings = new Dictionary<string, string?>
            {
                ["EmailDelivery:CredentialKeyId"] = "relay-test-v1",
                ["EmailDelivery:CredentialKey"] = CredentialKey
            };
            foreach (var (name, value) in changes ?? []) settings[name] = value;
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
        });

    /// <summary>Loopback relays and any port, for the fake peer only.</summary>
    protected static Dictionary<string, string?> Lab => new() { ["EmailDelivery:LabAllowPrivateDestinations"] = "true" };

    private protected static async Task<TestBrowser> PlatformAsync(WebApplicationFactory<Program> host)
    {
        var browser = new TestBrowser(host, "198.51.100.10");
        if (await browser.SignInAsync(Initial) == HttpStatusCode.OK)
            Assert.Equal(HttpStatusCode.NoContent, await browser.PostAsync("/api/admin/auth/password",
                new { oldPassword = Initial, newPassword = Replacement }));
        Assert.Equal(HttpStatusCode.OK, await browser.SignInAsync(Replacement));
        return browser;
    }

    private protected static async Task<(Guid Id, TestBrowser Browser)> TenantAsync(WebApplicationFactory<Program> host,
        TestBrowser platform, string name)
    {
        using var provisioned = await platform.SendAsync(HttpMethod.Post, "/api/admin/organizations",
            new { name, username = "admin", initialPassword = "tenant-temporary-password-1" });
        Assert.Equal(HttpStatusCode.Created, provisioned.StatusCode);
        var id = (await provisioned.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var browser = new TestBrowser(host, "198.51.100.20");
        Assert.Equal(HttpStatusCode.OK, await browser.SignInAsync("tenant-temporary-password-1", "admin", id));
        Assert.Equal(HttpStatusCode.NoContent, await browser.PostAsync("/api/admin/auth/password",
            new { oldPassword = "tenant-temporary-password-1", newPassword = TenantPassword }));
        Assert.Equal(HttpStatusCode.OK, await browser.SignInAsync(TenantPassword, "admin", id));
        return (id, browser);
    }

    private protected static async Task<JsonElement> ReadAsync(TestBrowser browser, string path)
    {
        using var response = await browser.SendAsync(HttpMethod.Get, path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private protected static async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(TestBrowser browser, string path, object body)
    {
        using var response = await browser.SendAsync(HttpMethod.Post, path, body);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(text));
    }

    protected static object Relay(string host = "smtp.example.com", int port = 587, string tls = "starttls",
        string username = "relay-user", string? password = "synthetic-relay-password") =>
        new { host, port, tls, username, password };

    protected static object Choice(string? selected, object? relay = null, long expectedRevision = 0,
        int retryWindowHours = 120, string returnPathMode = "sender") =>
        new { selected, relay, retryWindowHours, returnPathMode, expectedRevision };

    private protected static async Task<string?> CodeAsync(TestBrowser browser, string path, object body, HttpStatusCode expected)
    {
        var (status, result) = await SendAsync(browser, path, body);
        Assert.Equal(expected, status);
        return result.GetProperty("code").GetString();
    }

    protected async Task<object?> ScalarAsync(string sql)
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        return await command.ExecuteScalarAsync();
    }

    protected async Task ExecuteAsync(string sql)
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        await command.ExecuteNonQueryAsync();
    }
}
