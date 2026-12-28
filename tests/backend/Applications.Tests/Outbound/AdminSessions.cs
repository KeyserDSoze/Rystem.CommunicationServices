using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Outbound;

/// <summary>Signed-in administrators of two organizations over one host, for the outbound content suites (001).</summary>
public abstract class AdminSessions : PostgresHostFixture
{
    protected const string OrganizationPassword = "tenant-replacement-password-123";

    /// <summary>The first administrator, of the organization of the platform itself.</summary>
    protected async Task<HttpClient> SignedInAsync(WebApplicationFactory<Program> host)
    {
        var client = Client(host);
        Assert.Equal(HttpStatusCode.OK, (await Login(client, Initial)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Post(client, "password",
            new { oldPassword = Initial, newPassword = Replacement }, await Csrf(client))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Login(client, Replacement)).StatusCode);
        return client;
    }

    protected async Task<HttpClient> OtherOrganizationAsync(WebApplicationFactory<Program> host, HttpClient platform,
        string name = "Other")
    {
        const string initial = "tenant-initial-secret-123";
        using var created = await SendAsync(platform, "/api/admin/organizations",
            new { name, username = "admin", initialPassword = initial });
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

    protected static async Task<Guid> TenantOfAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonElement>("/api/admin/auth/me")).GetProperty("tenantId").GetGuid();

    protected static async Task<HttpResponseMessage> SendAsync(HttpClient client, string path, object payload)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-CSRF-TOKEN", await Csrf(client));
        return await client.SendAsync(request);
    }

    protected static async Task Refused(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync();
            var expected = $"{(int)status} {{\"code\":\"{code}\"}}";
            Assert.True(expected == $"{(int)response.StatusCode} {text}",
                $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri!.AbsolutePath}: expected {expected}, got {(int)response.StatusCode} {text}");
        }
    }

    protected async Task<T> ScalarAsync<T>(string sql)
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    protected async Task ExecuteAsync(string sql)
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        await command.ExecuteNonQueryAsync();
    }
}
