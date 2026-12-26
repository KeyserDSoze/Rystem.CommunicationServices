using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Mailboxes, aliases, users and receiving domains in the administration API (008-US-01, US-02).</summary>
public sealed class MailAdminHttpTests : TransportFixture
{
    private const string Mail = "/api/admin/mail", Domains = Mail + "/domains", Boxes = Mail + "/mailboxes",
        Aliases = Mail + "/aliases", Users = Mail + "/users", Settings = Mail + "/settings";
    private readonly Records dns = new();

    private sealed class Records : IDnsLookup
    {
        public Dictionary<(string, DnsRecordType), string[]> Published { get; } = [];
        public bool Down { get; set; }

        public Task<DnsLookupResult> LookupAsync(string name, DnsRecordType type, CancellationToken ct) =>
            Task.FromResult(Down ? new DnsLookupResult(DnsLookupStatus.Unavailable, [], name, false)
                : Published.TryGetValue((name, type), out var values)
                ? new DnsLookupResult(DnsLookupStatus.Ok, values.Select(x => new DnsAnswer(x, 60, 10)).ToArray(), name, false)
                : new DnsLookupResult(DnsLookupStatus.NxDomain, [], name, false));
    }

    private WebApplicationFactory<Program> MailHost(bool enabled = true) =>
        Host(new() { ["Mail:Enabled"] = enabled ? "true" : "false", ["MailPlatform:MxHostName"] = "mx.platform.test" })
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton<IDnsLookup>(dns)));

    private async Task<Guid> DomainAsync(Guid tenant, string name)
    {
        var id = Guid.NewGuid();
        await ExecuteAsync($"""
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{tenant}','{id}','{name}',repeat('x',84),true,clock_timestamp()+interval '1 hour')
            """);
        return id;
    }

    private static object Box(Guid domain, string localPart, string kind = "shared", Guid? owner = null, bool reuse = false,
        string? name = null) => new
    {
        domainId = domain, localPart, kind, displayName = name ?? localPart, ownerUserId = owner, reuseDeletedAddress = reuse
    };

    private static async Task<Guid> CreatedAsync(TestBrowser browser, string path, object body)
    {
        var (status, result) = await SendAsync(browser, path, body);
        Assert.True(status == HttpStatusCode.Created, $"{status}: {result}");
        return result.GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task The_endpoints_exist_only_when_mail_is_enabled_and_need_a_session_and_csrf()
    {
        await using var off = MailHost(enabled: false);
        using var administrator = await PlatformAsync(off);
        Assert.Equal(HttpStatusCode.NotFound, (await administrator.SendAsync(HttpMethod.Get, Boxes)).StatusCode);

        await using var host = MailHost();
        using var anonymous = new TestBrowser(host, "203.0.113.9");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.SendAsync(HttpMethod.Get, Boxes)).StatusCode);
        using var raw = Client(host);
        Assert.Equal(HttpStatusCode.OK, (await Login(raw, Replacement)).StatusCode);
        foreach (var path in new[] { Boxes, Aliases, Users, Settings, Domains + "/" + Guid.NewGuid() + "/enable" })
        {
            using var refused = await raw.PostAsJsonAsync(path, new { });
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }
    }

    [Theory]
    [InlineData("https://mail-settings.platform.test", true)]
    // Outlook only looks for its settings on the usual HTTPS port.
    [InlineData("https://mail-settings.platform.test:8443", false)]
    public async Task The_domain_setup_names_the_servers_of_mail_programs_once_there_are_mailboxes(string page, bool outlook)
    {
        await using var host = Host(new()
        {
            ["Mail:Enabled"] = "true", ["MailPlatform:MxHostName"] = "mx.platform.test",
            ["MailPlatform:ImapHostName"] = "imap.platform.test", ["MailPlatform:SubmissionHostName"] = "smtp.platform.test",
            ["MailUser:PublicUrl"] = page
        }).WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton<IDnsLookup>(dns)));
        using var admin = await PlatformAsync(host);
        var tenant = (Guid)(await ScalarAsync("SELECT tenant_id FROM administrators LIMIT 1"))!;
        var domain = await DomainAsync(tenant, "mail.test");
        async Task<(string Name, string? Value, string? Status)[]> ServicesAsync() =>
            (await ReadAsync(admin, $"/api/admin/email/domains/{domain}/dns")).GetProperty("records").EnumerateArray()
                .Where(x => x.GetProperty("type").GetString() == "SRV").Select(x => (x.GetProperty("name").GetString()!,
                    x.GetProperty("value").GetString(), x.GetProperty("check") is { ValueKind: System.Text.Json.JsonValueKind.Object } check
                        ? check.GetProperty("status").GetString() : null)).ToArray();

        Assert.Empty(await ServicesAsync());
        await CreatedAsync(admin, Boxes, Box(domain, "info"));

        (string, string)[] expected =
        [
            ("_imaps._tcp.mail.test", "0 1 993 imap.platform.test"), ("_submissions._tcp.mail.test", "0 1 465 smtp.platform.test"),
            ("_submission._tcp.mail.test", "0 1 587 smtp.platform.test"),
            .. outlook ? new[] { ("_autodiscover._tcp.mail.test", "0 0 443 mail-settings.platform.test") } : []
        ];
        Assert.Equal(expected, (await ServicesAsync()).Select(x => (x.Name, x.Value!)));
    }

    [Fact]
    public async Task An_administrator_sets_up_receiving_with_mailboxes_users_and_aliases()
    {
        await using var host = MailHost();
        using var admin = await PlatformAsync(host);
        var tenant = (Guid)(await ScalarAsync("SELECT tenant_id FROM administrators LIMIT 1"))!;
        var domain = await DomainAsync(tenant, "mail.test");

        var domains = (await ReadAsync(admin, Domains)).GetProperty("domains");
        Assert.Equal("disabled", domains[0].GetProperty("state").GetString());
        Assert.Equal("mx.platform.test", (await ReadAsync(admin, Domains)).GetProperty("mxHost").GetString());

        var anna = await CreatedAsync(admin, Users, new { login = "anna", displayName = "Anna Rossi" });
        Assert.Equal("already_exists", await CodeAsync(admin, Users, new { login = "Anna", displayName = "Other" }, HttpStatusCode.Conflict));
        var personal = await CreatedAsync(admin, Boxes, Box(domain, "Anna.Rossi", "user", anna, name: "Anna Rossi"));
        var info = await CreatedAsync(admin, Boxes, Box(domain, "info"));
        Assert.Equal("already_exists", await CodeAsync(admin, Boxes, Box(domain, "INFO"), HttpStatusCode.Conflict));
        Assert.Equal("mail_address_invalid", await CodeAsync(admin, Boxes, Box(domain, "a b"), HttpStatusCode.BadRequest));
        Assert.Equal("mail_address_invalid", await CodeAsync(admin, Boxes, Box(domain, "x@other.test"), HttpStatusCode.BadRequest));
        Assert.Equal("invalid_request", await CodeAsync(admin, Boxes, Box(domain, "solo", "user"), HttpStatusCode.BadRequest));

        var list = (await ReadAsync(admin, Boxes)).GetProperty("mailboxes");
        Assert.Equal(["anna.rossi@mail.test", "info@mail.test"], list.EnumerateArray().Select(x => x.GetProperty("address").GetString()).Order());
        Assert.Equal(10737418240L, list[0].GetProperty("quotaBytes").GetInt64());

        var sales = await CreatedAsync(admin, Aliases, new { domainId = domain, localPart = "sales", mailboxIds = new[] { personal, info } });
        Assert.Equal("already_exists", await CodeAsync(admin, Aliases, new { domainId = domain, localPart = "info", mailboxIds = new[] { info } }, HttpStatusCode.Conflict));
        Assert.Equal("invalid_request", await CodeAsync(admin, Aliases, new { domainId = domain, localPart = "empty", mailboxIds = Array.Empty<Guid>() }, HttpStatusCode.BadRequest));
        Assert.Equal(HttpStatusCode.NoContent, await admin.PostAsync($"{Aliases}/{sales}", new { enabled = true, mailboxIds = new[] { info } }));
        Assert.Equal(1, (await ReadAsync(admin, Aliases)).GetProperty("aliases")[0].GetProperty("mailboxIds").GetArrayLength());

        // Receiving: explicit, with a mailbox for postmaster, then only with the MX record pointing here.
        var enable = $"{Domains}/{domain}/enable";
        Assert.Equal("mail_postmaster_required", await CodeAsync(admin, enable, new { }, HttpStatusCode.BadRequest));
        Assert.Equal(HttpStatusCode.NoContent, await admin.PostAsync(enable, new { postmasterMailboxId = info }));
        var records = (await ReadAsync(admin, $"/api/admin/email/domains/{domain}/dns")).GetProperty("records");
        Assert.Contains(records.EnumerateArray(), x => x.GetProperty("purpose").GetString() == "inbound" &&
            x.GetProperty("value").GetString() == "10 mx.platform.test" && x.GetProperty("name").GetString() == "mail.test");
        var check = $"{Domains}/{domain}/check";
        Assert.Equal("mail_mx_not_ready", await CodeAsync(admin, check, new { }, HttpStatusCode.Conflict));
        dns.Published[("mail.test", DnsRecordType.Mx)] = ["mx.platform.test", "old.example.org"];
        Assert.Equal("mail_mx_not_ready", await CodeAsync(admin, check, new { }, HttpStatusCode.Conflict));
        dns.Published[("mail.test", DnsRecordType.Mx)] = ["MX.platform.test."];
        dns.Down = true;
        Assert.Equal("dns_unavailable", await CodeAsync(admin, check, new { }, HttpStatusCode.ServiceUnavailable));
        dns.Down = false;
        Assert.Equal(HttpStatusCode.NoContent, await admin.PostAsync(check, new { }));
        Assert.Equal("active", (await ReadAsync(admin, Domains)).GetProperty("domains")[0].GetProperty("state").GetString());
        Assert.Equal(HttpStatusCode.NoContent, await admin.PostAsync($"{Domains}/{domain}/catch-all", new { mailboxId = personal }));

        // Access to the shared mailbox, and what the administrator sees of a mailbox.
        Assert.Equal(HttpStatusCode.NoContent, await admin.PostAsync($"{Boxes}/{info}/access", new { userId = anna, read = true, write = true, sendAs = false }));
        var detail = await ReadAsync(admin, $"{Boxes}/{info}");
        Assert.True(detail.GetProperty("grants")[0].GetProperty("write").GetBoolean());
        Assert.Equal(6, detail.GetProperty("folders").GetArrayLength());
        Assert.Equal("inbox", detail.GetProperty("folders")[0].GetProperty("folder").GetString());
        Assert.Equal(0, detail.GetProperty("recent").GetArrayLength());
        Assert.Equal(HttpStatusCode.NoContent, await admin.PostAsync($"{Boxes}/{info}/access", new { userId = anna, read = false, write = false, sendAs = false }));
        Assert.Equal(0, (await ReadAsync(admin, $"{Boxes}/{info}")).GetProperty("grants").GetArrayLength());

        Assert.Equal(HttpStatusCode.NoContent, await admin.PostAsync($"{Boxes}/{info}", new
        {
            displayName = "Info desk", enabled = true, hold = true, quotaBytes = 1048576, quotaMessages = 10, retentionDays = 30
        }));
        Assert.Equal("mail_mailbox_held", await CodeAsync(admin, $"{Boxes}/{info}/delete", new { }, HttpStatusCode.Conflict));
        Assert.Equal(HttpStatusCode.NoContent, await admin.PostAsync($"{Boxes}/{info}", new
        {
            displayName = "Info desk", enabled = true, hold = false, quotaBytes = 1048576, quotaMessages = 10, retentionDays = (int?)null
        }));
        // The postmaster mailbox of a receiving domain stays.
        Assert.Equal("mail_mailbox_in_use", await CodeAsync(admin, $"{Boxes}/{info}/delete", new { }, HttpStatusCode.Conflict));

        // Deleting releases the address, which stays reserved for 30 days.
        Assert.Equal(HttpStatusCode.NoContent, await admin.PostAsync($"{Domains}/{domain}/catch-all", new { mailboxId = (Guid?)null }));
        Assert.Equal(HttpStatusCode.NoContent, await admin.PostAsync($"{Boxes}/{personal}/delete", new { }));
        Assert.Equal("mail_address_reserved", await CodeAsync(admin, Boxes, Box(domain, "anna.rossi"), HttpStatusCode.Conflict));
        await CreatedAsync(admin, Boxes, Box(domain, "anna.rossi", reuse: true));

        Assert.Equal("mail_domain_in_use", await CodeAsync(admin, $"/api/admin/email/domains/{domain}/release", new { }, HttpStatusCode.Conflict));
        Assert.Equal(HttpStatusCode.NoContent, await admin.PostAsync($"{Aliases}/{sales}/delete", new { }));
        Assert.Equal(HttpStatusCode.NoContent, await admin.PostAsync($"{Domains}/{domain}/disable", new { }));
        Assert.True((long)(await ScalarAsync("SELECT count(*) FROM mail_audit"))! >= 10);
    }

    [Fact]
    public async Task Each_organization_sees_and_changes_only_its_own_mail()
    {
        await using var host = MailHost();
        using var platform = await PlatformAsync(host);
        var mine = (Guid)(await ScalarAsync("SELECT tenant_id FROM administrators LIMIT 1"))!;
        var domain = await DomainAsync(mine, "mail.test");
        var box = await CreatedAsync(platform, Boxes, Box(domain, "info"));
        var (_, other) = await TenantAsync(host, platform, "Other");
        using var _ = other;
        Assert.Equal(0, (await ReadAsync(other, Boxes)).GetProperty("mailboxes").GetArrayLength());
        Assert.Equal(0, (await ReadAsync(other, Domains)).GetProperty("domains").GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, (await other.SendAsync(HttpMethod.Get, $"{Boxes}/{box}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, await other.PostAsync($"{Boxes}/{box}/delete", new { }));
        Assert.Equal(HttpStatusCode.NotFound, await other.PostAsync(Boxes, Box(domain, "intruder")));
        Assert.Equal(HttpStatusCode.NotFound, await other.PostAsync($"{Domains}/{domain}/enable", new { postmasterMailboxId = box }));
        Assert.Equal(HttpStatusCode.NotFound, await other.PostAsync(Aliases, new { domainId = domain, localPart = "x", mailboxIds = new[] { box } }));
    }

    [Fact]
    public async Task Receiving_settings_are_versioned_and_bounded()
    {
        await using var host = MailHost();
        using var admin = await PlatformAsync(host);
        var current = await ReadAsync(admin, Settings);
        Assert.True(current.GetProperty("malwareScanRequired").GetBoolean());
        Assert.Equal(0, current.GetProperty("version").GetInt64());
        object Value(long version, int maximum = 26214400, string[]? blocked = null) => new
        {
            malwareScanRequired = false, maxMessageBytes = maximum, dmarcRejectToJunk = true,
            allowedSenders = new[] { "Partner@Example.org", "example.net" }, blockedSenders = blocked ?? [],
            defaultQuotaBytes = 2147483648L, defaultQuotaMessages = 1000L, trashJunkDays = 14, retentionDays = (int?)null,
            acceptPerMinute = 100, version
        };
        Assert.Equal(HttpStatusCode.NoContent, await admin.PostAsync(Settings, Value(0)));
        Assert.Equal("version_conflict", await CodeAsync(admin, Settings, Value(0), HttpStatusCode.Conflict));
        current = await ReadAsync(admin, Settings);
        Assert.Equal((1L, "partner@example.org"),
            (current.GetProperty("version").GetInt64(), current.GetProperty("allowedSenders")[0].GetString()));
        Assert.Equal("invalid_request", await CodeAsync(admin, Settings, Value(1, maximum: 100), HttpStatusCode.BadRequest));
        Assert.Equal("invalid_request", await CodeAsync(admin, Settings, Value(1, blocked: ["not an address"]), HttpStatusCode.BadRequest));
    }
}
