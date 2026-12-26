using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Authentication;
using Rystem.CommunicationServices.Infrastructures.Mail.Identity;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>The browser of a mail user on the mail settings page: its own cookies, its origin and, once signed in,
/// the CSRF token of its session.</summary>
internal sealed class UserBrowser(WebApplicationFactory<Program> host, string peer = "203.0.113.20") : IDisposable
{
    public const string Session = "__Host-rystem-mail", State = "__Host-rystem-mail-state", Origin = "https://localhost";

    private readonly HttpClient client = host.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri(Origin), AllowAutoRedirect = false, HandleCookies = false
    });

    public Dictionary<string, string> Cookies { get; } = new(StringComparer.Ordinal);
    public List<string> SetCookies { get; } = [];
    public string? Csrf { get; set; }
    /// <summary>What the edge in front of the page says the client address is.</summary>
    public string? Forwarded { get; set; }

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null,
        string? origin = Origin, bool csrf = true, string? fetchSite = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.Add("X-Test-Peer", peer);
        if (Forwarded is not null) request.Headers.Add("X-Forwarded-For", Forwarded);
        if (method != HttpMethod.Get && origin is not null) request.Headers.Add("Origin", origin);
        if (fetchSite is not null) request.Headers.Add("Sec-Fetch-Site", fetchSite);
        if (method != HttpMethod.Get && csrf && Csrf is not null) request.Headers.Add("X-CSRF-TOKEN", Csrf);
        if (Cookies.Count > 0) request.Headers.Add("Cookie", string.Join("; ", Cookies.Select(x => x.Key + "=" + x.Value)));
        var response = await client.SendAsync(request);
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
            foreach (var value in values)
            {
                SetCookies.Add(value);
                var pair = value.Split(';')[0].Split('=', 2);
                if (pair[1].Length == 0) Cookies.Remove(pair[0]);
                else Cookies[pair[0]] = Uri.UnescapeDataString(pair[1]);
            }
        return response;
    }

    public async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(string path, object body, string? origin = Origin,
        bool csrf = true)
    {
        using var response = await SendAsync(HttpMethod.Post, "/api/user/" + path, body, origin, csrf);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : default);
    }

    /// <summary>The session of this browser; keeps its CSRF token. Null when signed out.</summary>
    public async Task<JsonElement?> SessionAsync()
    {
        using var response = await SendAsync(HttpMethod.Get, "/api/user/session");
        if (response.StatusCode == HttpStatusCode.Unauthorized) return null;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Csrf = body.GetProperty("csrfToken").GetString();
        return body;
    }

    public async Task<JsonElement> ReadAsync(string path)
    {
        using var response = await SendAsync(HttpMethod.Get, "/api/user/" + path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    public void Dispose() => client.Dispose();
}

/// <summary>One organization with a mail user, the administration and the mail settings page on one Testing host,
/// the page on the restricted role of deploy/database, and a synthetic identity provider.</summary>
public abstract class UserPageFixture : TransportFixture
{
    protected const string Admin = "/api/admin/mail", Address = "anna@mail.test";
    internal MailLab lab = null!;
    protected Guid tenant, domain, anna, mailbox;
    internal readonly FakeIdentityProvider provider = new();
    internal WebApplicationFactory<Program> host = null!;
    internal TestBrowser admin = null!;

    internal async Task<IAsyncDisposable> StartAsync(Dictionary<string, string?>? changes = null)
    {
        lab = await MailLab.CreateAsync(ScopedConnection, schema);
        var settings = new Dictionary<string, string?>
        {
            ["Mail:Enabled"] = "true", ["MailPlatform:MxHostName"] = "mx.platform.test",
            ["MailPlatform:ImapHostName"] = "imap.platform.test", ["MailPlatform:SubmissionHostName"] = "smtp.platform.test",
            ["ContentStorage:Mode"] = "Local", ["ContentStorage:Local:Path"] = lab.Folder,
            ["ContentStorage:Encryption:ActiveKeyId"] = "k1",
            ["ContentStorage:Encryption:Keys:k1"] = Convert.ToBase64String(lab.Key),
            ["MailUser:Enabled"] = "true", ["MailUser:PublicUrl"] = UserBrowser.Origin,
            ["ConnectionStrings:PostgresMailUser"] = await lab.RoleAsync("rystem_mail_user")
        };
        foreach (var (name, value) in changes ?? []) settings[name] = value;
        host = Host(settings).WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton(new OidcProviderClient(provider, TimeProvider.System));
            services.AddSingleton<IStartupFilter, PeerFilter>();
        }));
        admin = await PlatformAsync(host);
        tenant = await lab.ScalarAsync<Guid>("SELECT id FROM tenants WHERE name = 'Default'");
        domain = await lab.DomainAsync(tenant, "mail.test");
        anna = await lab.PrincipalAsync(tenant);
        mailbox = await lab.MailboxAsync(tenant, domain, Address, anna);
        return new Running(host, lab);
    }

    // The host's database pools would otherwise stay open and use up the server's connections during a full run.
    private sealed class Running(WebApplicationFactory<Program> host, MailLab lab) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await host.DisposeAsync();
            await lab.DisposeAsync();
        }
    }

    internal async Task<string> InviteAsync(Guid? user = null, TestBrowser? by = null)
    {
        var (status, body) = await SendAsync(by ?? admin, $"{Admin}/users/{user ?? anna}/invitations", new { });
        Assert.Equal(HttpStatusCode.Created, status);
        return body.GetProperty("code").GetString()!;
    }

    /// <summary>A browser signed in with a fresh invitation.</summary>
    internal async Task<UserBrowser> InvitedAsync(Guid? user = null, string address = Address)
    {
        var browser = new UserBrowser(host);
        var (status, _) = await browser.PostAsync("invitation", new { address, code = await InviteAsync(user) });
        Assert.Equal(HttpStatusCode.NoContent, status);
        Assert.NotNull(await browser.SessionAsync());
        return browser;
    }

    internal async Task<Guid> ProviderAsync(bool linkByEmail = false, TestBrowser? by = null, string? issuer = null,
        string name = "Contoso ID")
    {
        var (status, body) = await SendAsync(by ?? admin, $"{Admin}/identity-providers", new
        {
            name, issuer = issuer ?? provider.Issuer, clientId = "web-client", audiences = new[] { "api://mail" },
            requiredScope = "mail.access", algorithms = new[] { "RS256" }, linkByEmail, enabled = true
        });
        Assert.Equal(HttpStatusCode.Created, status);
        return body.GetProperty("id").GetGuid();
    }

    internal async Task<HttpStatusCode> LinkAsync(Guid providerId, string subject, Guid? user = null) =>
        (await SendAsync(admin, $"{Admin}/users/{user ?? anna}/identities", new { providerId, subject })).Status;

    /// <summary>Starts a web sign-in and answers with the provider address the browser is sent to.</summary>
    internal static async Task<string> BeginAsync(UserBrowser browser, Guid providerId, string address = Address)
    {
        var (status, body) = await browser.PostAsync("oidc/start", new { address, providerId });
        Assert.Equal(HttpStatusCode.OK, status);
        return body.GetProperty("url").GetString()!;
    }

    internal static string StateOf(string url) => System.Web.HttpUtility.ParseQueryString(new Uri(url).Query)["state"]!;

    /// <summary>The provider sends the browser back: where the page is told to go.</summary>
    internal static async Task<string> ReturnAsync(UserBrowser browser, string query)
    {
        using var response = await browser.SendAsync(HttpMethod.Get, "/api/user/oidc/callback?" + query);
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return response.Headers.Location!.OriginalString;
    }

    internal async Task<string> SignInAsync(UserBrowser browser, Guid providerId, string subject = "subject-anna",
        Dictionary<string, object>? claims = null, string address = Address)
    {
        var url = await BeginAsync(browser, providerId, address);
        return await ReturnAsync(browser, $"code={provider.Authorize(url, subject, claims)}&state={StateOf(url)}");
    }

    /// <summary>The messages of a user's Inbox, oldest first.</summary>
    internal async Task<List<MimeMessage>> InboxAsync(Guid? box = null)
    {
        var references = new List<ContentReference>();
        await using (var command = lab.Owner.CreateCommand($"""
            SELECT c.tenant_id, c.id, c.length, c.sha256, c.envelope FROM mail_entries e
            JOIN mail_folders f ON f.id = e.folder_id AND f.special = 1 AND f.mailbox_id = '{box ?? mailbox}'
            JOIN mail_content c ON c.tenant_id = e.tenant_id AND c.id = e.content_id AND c.stored
            ORDER BY e.uid
            """))
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                references.Add(new(new(reader.GetGuid(0), reader.GetGuid(1)), reader.GetInt64(2), reader.GetString(3),
                    reader.GetFieldValue<byte[]>(4)));
        var messages = new List<MimeMessage>();
        foreach (var reference in references)
        {
            await using var stream = await lab.Content.OpenReadAsync(reference, 0, default);
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);
            copy.Position = 0;
            messages.Add(await MimeMessage.LoadAsync(copy));
        }
        return messages;
    }
}
