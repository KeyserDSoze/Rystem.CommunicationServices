using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Outbound;

/// <summary>The attachment and scan policy of an organization over HTTP (001-FR-004, FR-019, US-001-04).</summary>
[Collection("DKIM signing")]
public sealed class AttachmentPolicyHttpTests : AdminSessions
{
    private const string Policy = "/api/admin/email/attachment-policy";

    private WebApplicationFactory<Program> Host(bool configured = false) =>
        MakeFactory(Initial).WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EmailAttachments:Enabled"] = null,
                ["ContentScanner:Clamd:Host"] = configured ? "clamav.internal.invalid" : null
            })));

    private static object Save(string scan = "off", int count = 3, long per = 1_000, long total = 2_000, long version = 0) =>
        new
        {
            malwareScan = scan, maxAttachmentsPerMessage = count, maxBytesPerAttachment = per,
            maxTotalBytesPerMessage = total, expectedVersion = version
        };

    private static (string, int, long, long, long) Values(JsonElement x) => (x.GetProperty("malwareScan").GetString()!,
        x.GetProperty("maxAttachmentsPerMessage").GetInt32(), x.GetProperty("maxBytesPerAttachment").GetInt64(),
        x.GetProperty("maxTotalBytesPerMessage").GetInt64(), x.GetProperty("version").GetInt64());

    [Fact]
    public async Task An_organization_without_a_policy_reads_the_ceilings_and_required_scanning()
    {
        await using var host = Host();
        using var client = await SignedInAsync(host);
        using var response = await client.GetAsync(Policy);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(("required", 20, 52_428_800L, 52_428_800L, 0L), Values(body));
        Assert.Equal((20, 52_428_800L), (body.GetProperty("ceilings").GetProperty("maxAttachmentsPerMessage").GetInt32(),
            body.GetProperty("ceilings").GetProperty("maxBytesPerMessage").GetInt64()));
        Assert.False(body.GetProperty("attachmentsConfigured").GetBoolean());
        Assert.False(body.GetProperty("scannerConfigured").GetBoolean());

        await using var other = Host(configured: true);
        using var configured = Client(other);
        Assert.Equal(HttpStatusCode.OK, (await Login(configured, Replacement)).StatusCode);
        var text = await configured.GetStringAsync(Policy);
        Assert.True(JsonDocument.Parse(text).RootElement.GetProperty("scannerConfigured").GetBoolean());
        Assert.DoesNotContain("internal", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_change_is_versioned_audited_and_refused_above_the_ceilings()
    {
        await using var host = Host();
        using var client = await SignedInAsync(host);
        var tenant = await TenantOfAsync(client);

        using (var saved = await SendAsync(client, Policy, Save()))
            Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        Assert.Equal(("off", 3, 1_000L, 2_000L, 1L), Values(await client.GetFromJsonAsync<JsonElement>(Policy)));
        await Refused(await SendAsync(client, Policy, Save(version: 0)), HttpStatusCode.Conflict, "version_conflict");
        await Refused(await SendAsync(client, Policy, Save(version: 7)), HttpStatusCode.Conflict, "version_conflict");
        foreach (var invalid in new object[]
        {
            Save(count: 21, version: 1), Save(count: -1, version: 1), Save(total: 52_428_801, version: 1),
            Save(per: 3_000, version: 1), Save(per: 0, version: 1), Save(scan: "sometimes", version: 1),
            Save(version: -1), new { malwareScan = "off", expectedVersion = 1 },
            new { malwareScan = "off", maxAttachmentsPerMessage = 1, maxBytesPerAttachment = 1, maxTotalBytesPerMessage = 1 },
            new { malwareScan = "off", maxAttachmentsPerMessage = 1, maxBytesPerAttachment = 1, maxTotalBytesPerMessage = 1,
                expectedVersion = 1, surprise = 1 }
        })
            await Refused(await SendAsync(client, Policy, invalid), HttpStatusCode.BadRequest, "invalid_request");
        Assert.Equal(("off", 3, 1_000L, 2_000L, 1L), Values(await client.GetFromJsonAsync<JsonElement>(Policy)));

        using (var disabled = await SendAsync(client, Policy, Save("required", 0, 2_000, 2_000, 1)))
            Assert.Equal(HttpStatusCode.NoContent, disabled.StatusCode);
        Assert.Equal(("required", 0, 2_000L, 2_000L, 2L), Values(await client.GetFromJsonAsync<JsonElement>(Policy)));
        Assert.Equal("1:off:3:1000:2000,2:required:0:2000:2000", await ScalarAsync<string>(
            "SELECT string_agg(concat_ws(':', version, malware_scan, max_attachments, max_attachment_bytes, max_total_bytes), ',' "
            + $"ORDER BY version) FROM email_attachment_policy_audit WHERE tenant_id = '{tenant}' AND actor_administrator_id IS NOT NULL"));
    }

    [Fact]
    public async Task Only_a_ready_administrator_of_the_organization_reads_and_changes_it()
    {
        await using var host = Host();
        using var anonymous = Client(host);
        await Refused(await anonymous.GetAsync(Policy), HttpStatusCode.Unauthorized, "unauthorized");
        await Refused(await SendAsync(anonymous, Policy, Save()), HttpStatusCode.Unauthorized, "unauthorized");
        using var initial = Client(host);
        Assert.Equal(HttpStatusCode.OK, (await Login(initial, Initial)).StatusCode);
        await Refused(await initial.GetAsync(Policy), HttpStatusCode.Forbidden, "forbidden");
        await Refused(await SendAsync(initial, Policy, Save()), HttpStatusCode.Forbidden, "forbidden");

        using var client = await SignedInAsync(host);
        await Refused(await client.PostAsJsonAsync(Policy, Save()), HttpStatusCode.BadRequest, "csrf_invalid");
        using (var saved = await SendAsync(client, Policy, Save()))
            Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        using var other = await OtherOrganizationAsync(host, client);
        Assert.Equal(("required", 20, 52_428_800L, 52_428_800L, 0L), Values(await other.GetFromJsonAsync<JsonElement>(Policy)));
        using (var saved = await SendAsync(other, Policy, Save("required", 1, 10, 10)))
            Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        Assert.Equal(("off", 3, 1_000L, 2_000L, 1L), Values(await client.GetFromJsonAsync<JsonElement>(Policy)));
    }
}
