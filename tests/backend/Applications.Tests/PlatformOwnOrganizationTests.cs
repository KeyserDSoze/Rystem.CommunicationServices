using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Rystem.CommunicationServices.Business.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

[Collection("DKIM signing")]
public sealed class PlatformOwnOrganizationTests : PostgresHostFixture
{
    private const string Domains = "/api/admin/email/domains";
    private const string Senders = "/api/admin/email/senders";
    private const string Groups = "/api/admin/email/sender-groups";
    private const string Keys = "/api/admin/email/api-keys";
    private const string Members = "/api/admin/organizations/current/administrators";
    private const string TenantInitial = "tenant-temporary-password-1";
    private const string TenantReplacement = "tenant-replacement-password-1";
    private const string MemberInitial = "member-temporary-password-1";

    [Fact]
    public async Task The_platform_administrator_manages_its_own_organization_and_no_other()
    {
        var dns = new Records();
        await using var host = MakeFactory(Initial).WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services => services.AddSingleton<IDomainDns>(dns));
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EmailDkim:Enabled"] = "true",
                ["EmailDkim:WrappingKeyId"] = "platform-test-kek",
                ["EmailDkim:WrappingKeyBase64"] = Convert.ToBase64String(Enumerable.Range(1, 32).Select(x => (byte)x).ToArray())
            }));
        });
        using var platform = new TestBrowser(host, "198.51.100.10");
        await FirstAccessAsync(platform, "admin", Initial, Replacement, null);

        // Another organization with its own resources.
        using var provisioned = await platform.SendAsync(HttpMethod.Post, "/api/admin/organizations",
            new { name = "Other", username = "admin", initialPassword = TenantInitial });
        Assert.Equal(HttpStatusCode.Created, provisioned.StatusCode);
        var otherId = (await provisioned.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        using var other = new TestBrowser(host, "198.51.100.20");
        await FirstAccessAsync(other, "admin", TenantInitial, TenantReplacement, otherId);
        var foreign = await BuildAsync(other, dns, "other.rystem.com");

        var own = await BuildAsync(platform, dns, "platform.rystem.com");
        foreach (var (path, id) in new[] { (Domains, own.Domain), (Senders, own.Sender), (Groups, own.Group), (Keys, own.Key) })
        {
            var listed = await ListAsync(platform, path);
            Assert.Equal(id, Assert.Single(listed).GetProperty("id").GetGuid());
        }
        Assert.Equal("active", Assert.Single(await ListAsync(platform, Domains + "/" + own.Domain + "/dkim")).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Created,
            (await platform.SendAsync(HttpMethod.Post, Members, new { username = "second", initialPassword = MemberInitial })).StatusCode);
        Assert.Equal(2, (await ListAsync(platform, Members)).Count);
        Assert.Equal(HttpStatusCode.NoContent, (await platform.SendAsync(HttpMethod.Post,
            "/api/admin/email/suppressions", new { address = "nobody@example.net" })).StatusCode);

        var foreignMember = (await ListAsync(other, Members))[0].GetProperty("id").GetGuid();
        foreach (var (path, body) in new (string, object)[]
        {
            (Domains + $"/{foreign.Domain}/verify", new { }),
            (Domains + $"/{foreign.Domain}/enabled", new { enabled = false }),
            (Domains + $"/{foreign.Domain}/release", new { }),
            (Domains + $"/{foreign.Domain}/dkim", new { }),
            (Domains + $"/{foreign.Domain}/dkim/{foreign.Dkim}/revoke", new { }),
            (Senders + $"/{foreign.Sender}/enabled", new { enabled = false }),
            (Groups + $"/{foreign.Group}/enabled", new { enabled = false, expectedVersion = 1 }),
            (Groups + $"/{own.Group}/members/{foreign.Sender}", new { included = true, expectedVersion = 1 }),
            (Keys + $"/{foreign.Key}/revoke", new { }),
            (Keys + $"/{foreign.Key}/rotate", new { lifetimeDays = 30 }),
            (Members + $"/{foreignMember}/enabled", new { enabled = false }),
            (Members + $"/{foreignMember}/reset", new { temporaryPassword = "reset-temporary-password-1" })
        })
        {
            using var response = await platform.SendAsync(HttpMethod.Post, path, body);
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, path + " answered " + (int)response.StatusCode);
        }
        using var granted = await platform.SendAsync(HttpMethod.Post, Keys, new
        {
            name = "Foreign grant", lifetimeDays = 30,
            grants = new[] { new { action = "email.send", target = "sender", targetId = foreign.Sender } }
        });
        Assert.False(granted.IsSuccessStatusCode);
        // Nothing of the other organization changed.
        Assert.True(Assert.Single(await ListAsync(other, Domains)).GetProperty("enabled").GetBoolean());
        Assert.True(Assert.Single(await ListAsync(other, Senders)).GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, Assert.Single(await ListAsync(other, Keys)).GetProperty("revokedAt").ValueKind);
    }

    private sealed record Resources(Guid Domain, Guid Dkim, Guid Sender, Guid Group, Guid Key);

    /// <summary>Domain, DKIM, sender, group and API key, as one administrator would create them.</summary>
    private static async Task<Resources> BuildAsync(TestBrowser browser, Records dns, string name)
    {
        var domain = await CreatedAsync(browser, Domains, new { name });
        var domainId = domain.GetProperty("id").GetGuid();
        dns.Values[domain.GetProperty("txtName").GetString()!] = [domain.GetProperty("txtValue").GetString()!];
        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync(HttpMethod.Post, $"{Domains}/{domainId}/verify", new { })).StatusCode);
        await CreatedAsync(browser, $"{Domains}/{domainId}/dkim", new { });
        var dkim = Assert.Single(await ListAsync(browser, $"{Domains}/{domainId}/dkim"));
        var dkimId = dkim.GetProperty("id").GetGuid();
        dns.Values[dkim.GetProperty("txtName").GetString()!] = [dkim.GetProperty("txtValue").GetString()!];
        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync(HttpMethod.Post, $"{Domains}/{domainId}/dkim/{dkimId}/verify", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await browser.SendAsync(HttpMethod.Post,
            $"{Domains}/{domainId}/dkim/{dkimId}/activate", new { expectedActiveKeyId = (Guid?)null })).StatusCode);
        var sender = (await CreatedAsync(browser, Senders, new { domainId, address = "ops@" + name })).GetProperty("id").GetGuid();
        var group = (await CreatedAsync(browser, Groups, new { name = "Operations" })).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync(HttpMethod.Post, $"{Groups}/{group}/members/{sender}",
            new { included = true, expectedVersion = 0 })).StatusCode);
        var key = (await CreatedAsync(browser, Keys, new
        {
            name = "Integration", lifetimeDays = 30,
            grants = new[] { new { action = "email.send", target = "sender", targetId = sender } }
        })).GetProperty("key").GetProperty("id").GetGuid();
        return new(domainId, dkimId, sender, group, key);
    }

    private static async Task<JsonElement> CreatedAsync(TestBrowser browser, string path, object body)
    {
        using var response = await browser.SendAsync(HttpMethod.Post, path, body);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<List<JsonElement>> ListAsync(TestBrowser browser, string path)
    {
        using var response = await browser.SendAsync(HttpMethod.Get, path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToList();
    }

    private static async Task FirstAccessAsync(TestBrowser browser, string username, string initial, string replacement, Guid? tenantId)
    {
        Assert.Equal(HttpStatusCode.OK, await browser.SignInAsync(initial, username, tenantId));
        Assert.Equal(HttpStatusCode.NoContent, await browser.PostAsync("/api/admin/auth/password",
            new { oldPassword = initial, newPassword = replacement }));
        Assert.Equal(HttpStatusCode.OK, await browser.SignInAsync(replacement, username, tenantId));
    }

    private sealed class Records : IDomainDns
    {
        public Dictionary<string, string[]> Values { get; } = new(StringComparer.Ordinal);
        public Task<IReadOnlyList<string>?> ReadTxtAsync(string name, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>?>(Values.TryGetValue(name, out var values) ? values : []);
    }
}
