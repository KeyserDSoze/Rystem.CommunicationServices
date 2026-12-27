using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

// TestServer has no network peer; the test names it.
internal sealed class PeerFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((http, inner) =>
        {
            if (IPAddress.TryParse(http.Request.Headers["X-Test-Peer"], out var peer)) http.Connection.RemoteIpAddress = peer;
            return inner(http);
        });
        next(app);
    };
}

/// <summary>One browser with its own cookie jar, so a cookie can be read, copied or forged.</summary>
internal sealed class TestBrowser : IDisposable
{
    private readonly HttpClient client;
    private readonly Dictionary<string, string> cookies = new(StringComparer.Ordinal);
    private readonly string peer;
    private readonly string? forwarded;

    public const string Device = "__Host-rystem-device";

    public TestBrowser(WebApplicationFactory<Program> host, string peer, string? forwarded = null)
    {
        this.peer = peer;
        this.forwarded = forwarded;
        client = host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false
        });
    }

    public string? Cookie(string name) => cookies.GetValueOrDefault(name);
    public void SetCookie(string name, string value) => cookies[name] = value;

    public TestBrowser MoveTo(WebApplicationFactory<Program> host)
    {
        var moved = new TestBrowser(host, peer, forwarded);
        // Only the known-browser cookie outlives the visit.
        if (Cookie(Device) is { } device) moved.SetCookie(Device, device);
        return moved;
    }

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, bool forged = false)
    {
        string? token = null;
        if (method != HttpMethod.Get && !forged)
        {
            using var csrf = await RawAsync(HttpMethod.Get, "/api/admin/auth/csrf", null, null);
            Assert.Equal(HttpStatusCode.OK, csrf.StatusCode);
            token = (await csrf.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        }
        return await RawAsync(method, path, body, token);
    }

    public async Task<HttpStatusCode> PostAsync(string path, object body)
    {
        using var response = await SendAsync(HttpMethod.Post, path, body);
        return response.StatusCode;
    }

    public Task<HttpResponseMessage> PostSignInAsync(string password, string username = "admin", Guid? tenantId = null) =>
        SendAsync(HttpMethod.Post, "/api/admin/auth/login", new { username, password, tenantId });

    /// <summary>Signs in with a second-factor code and answers with the status and the refusal code.</summary>
    public async Task<(HttpStatusCode Status, string? Code)> SignInWithCodeAsync(string password, string? code,
        string username = "admin", Guid? tenantId = null)
    {
        using var response = await SendAsync(HttpMethod.Post, "/api/admin/auth/login", new { username, password, tenantId, code });
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (response.StatusCode, body.TryGetProperty("code", out var refusal) ? refusal.GetString() : null);
    }

    public async Task<HttpStatusCode> SignInAsync(string password, string username = "admin", Guid? tenantId = null)
    {
        using var response = await PostSignInAsync(password, username, tenantId);
        return response.StatusCode;
    }

    private async Task<HttpResponseMessage> RawAsync(HttpMethod method, string path, object? body, string? csrf)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.Add("X-Test-Peer", peer);
        if (forwarded is not null) request.Headers.Add("X-Forwarded-For", forwarded);
        if (csrf is not null) request.Headers.Add("X-CSRF-TOKEN", csrf);
        if (cookies.Count > 0) request.Headers.Add("Cookie", string.Join("; ", cookies.Select(x => x.Key + "=" + x.Value)));
        var response = await client.SendAsync(request);
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
            foreach (var value in values)
            {
                var pair = value.Split(';')[0].Split('=', 2);
                if (pair[1].Length == 0) cookies.Remove(pair[0]);
                else cookies[pair[0]] = Uri.UnescapeDataString(pair[1]);
            }
        return response;
    }

    public void Dispose() => client.Dispose();
}
