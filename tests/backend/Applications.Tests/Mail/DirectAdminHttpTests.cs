using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

/// <summary>Direct delivery in the administration API: platform settings, sending addresses, checks, the organization
/// pause and what sender domains need (002-US-02, US-03, FR-040, FR-041, FR-047).</summary>
public sealed class DirectAdminHttpTests : TransportFixture
{
    private const string Settings = Delivery + "/settings", Addresses = Delivery + "/addresses",
        Preflight = Delivery + "/preflight", Readiness = "/api/admin/email/sender-readiness",
        Messages = "/api/admin/email/messages";
    private readonly Records dns = new();

    private sealed class Records : IDnsLookup
    {
        public Dictionary<(string, DnsRecordType), DnsAnswer> Published { get; } = [];
        public int Lookups { get; private set; }

        public Task<DnsLookupResult> LookupAsync(string name, DnsRecordType type, CancellationToken ct)
        {
            Lookups++;
            return Task.FromResult(Published.TryGetValue((name, type), out var answer)
                ? new DnsLookupResult(DnsLookupStatus.Ok, [answer], name, false)
                : new DnsLookupResult(DnsLookupStatus.NxDomain, [], name, false));
        }
    }

    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> DirectHost() =>
        Host(new() { ["EmailTemplates:Enabled"] = "true" }).WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton<IDnsLookup>(dns)));

    private static object PlatformSettings(long revision, string? bounce = "MX.platform.test.", string? label = "bounce",
        string[]? blocklists = null, int tenantPerMinute = 100) => new
    {
        bounceHost = bounce, spfInclude = "spf.platform.test", returnPathLabel = label,
        probeDomains = new[] { "probe.example.org" }, blocklists = blocklists ?? ["zen.spamhaus.org"],
        limits = new { destinationSessions = 2, destinationPerMinute = 30, addressSessions = 20, tenantConcurrent = 10, tenantPerMinute },
        warmupCaps = new[] { 50, 100 }, expectedRevision = revision
    };

    private static object Address(long revision, Guid? id = null, string publicAddress = "93.184.215.14",
        string ehlo = "Out.platform.test", bool enabled = true, string local = "10.0.0.5") => new
    {
        id, publicAddress, localAddress = local, ehloName = ehlo, enabled, paused = false, staticConfirmed = true,
        warmup = true, expectedRevision = revision
    };

    private Task PassChecksAsync() => ExecuteAsync("""
        INSERT INTO email_delivery_preflights(node,address_id,checked_at,address_revision,checks_revision,passed,checks)
            SELECT 'node-1',a.id,clock_timestamp(),a.checks_revision,s.checks_revision,true,
                '[{"check":2,"outcome":"passed","code":"matches"}]'
            FROM email_direct_addresses a, email_direct_settings s
        """);

    private async Task DomainAsync(Guid tenant, Guid domain, string name) => await ExecuteAsync($"""
        INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
            VALUES ('{tenant}','{domain}','{name}',repeat('x',84),true,clock_timestamp()+interval '1 hour');
        INSERT INTO email_senders(tenant_id,id,domain_id,address)
            VALUES ('{tenant}','{domain}','{domain}','sender@{name}');
        INSERT INTO email_dkim_keys(tenant_id,domain_id,id,public_key,wrapping_key_id,envelope,lifecycle_state,
                publication_version,publication_verified_until,publication_domain_version)
            VALUES ('{tenant}','{domain}',gen_random_uuid(),repeat('A',392),'synthetic',decode(repeat('00',64),'hex'),
                'active',0,clock_timestamp()+interval '1 hour',0)
        """);

    [Fact]
    public async Task Only_the_platform_administrator_manages_direct_delivery()
    {
        await using var host = DirectHost();
        using var anonymous = new TestBrowser(host, "203.0.113.9");
        using var platform = await PlatformAsync(host);
        var (tenantId, tenant) = await TenantAsync(host, platform, "Tenant one");
        using var _ = tenant;
        var pause = $"{Delivery}/organizations/{tenantId}/pause";
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.SendAsync(HttpMethod.Get, Settings)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.SendAsync(HttpMethod.Get, Readiness)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await tenant.SendAsync(HttpMethod.Get, Settings)).StatusCode);
        foreach (var path in new[] { Settings, Settings + "/enabled", Addresses, Preflight, pause })
            Assert.Equal(HttpStatusCode.Forbidden, await tenant.PostAsync(path, new { }));
        using var raw = Client(host);
        Assert.Equal(HttpStatusCode.OK, (await Login(raw, Replacement)).StatusCode);
        foreach (var path in new[] { Settings, Settings + "/enabled", Addresses, Preflight, pause,
            Readiness + "/" + Guid.NewGuid() + "/check" })
        {
            using var response = await raw.PostAsync(path, new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("csrf_invalid", await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task Platform_settings_and_addresses_are_validated_and_versioned()
    {
        await using var host = DirectHost();
        using var platform = await PlatformAsync(host);
        var view = await ReadAsync(platform, Settings);
        Assert.Equal((false, 1L, "bounce"), (view.GetProperty("enabled").GetBoolean(),
            view.GetProperty("revision").GetInt64(), view.GetProperty("returnPathLabel").GetString()));
        Assert.Equal(["zen.spamhaus.org"], view.GetProperty("blocklists").EnumerateArray().Select(x => x.GetString()!));

        foreach (var invalid in new[] { PlatformSettings(1, bounce: "not a host"), PlatformSettings(1, label: "Bad Label"),
            PlatformSettings(1, blocklists: []), PlatformSettings(1, tenantPerMinute: 0), new { expectedRevision = 1 } })
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(platform, Settings, invalid)).Status);
        var (status, saved) = await SendAsync(platform, Settings, PlatformSettings(1));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(("mx.platform.test", 2L), (saved.GetProperty("bounceHost").GetString(), saved.GetProperty("revision").GetInt64()));
        Assert.Equal("version_conflict", await CodeAsync(platform, Settings, PlatformSettings(1), HttpStatusCode.Conflict));

        foreach (var invalid in new[] { Address(0, publicAddress: "not-an-ip"), Address(0, publicAddress: "127.0.0.1"),
            Address(0, publicAddress: "0.0.0.0"), Address(0, ehlo: "localhost") })
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(platform, Addresses, invalid)).Status);
        (status, saved) = await SendAsync(platform, Addresses, Address(0));
        Assert.Equal(HttpStatusCode.OK, status);
        var address = Assert.Single(saved.GetProperty("addresses").EnumerateArray());
        Assert.Equal(("93.184.215.14", "out.platform.test", false, 1L, 1), (address.GetProperty("publicAddress").GetString(),
            address.GetProperty("ehloName").GetString(), address.GetProperty("usable").GetBoolean(),
            address.GetProperty("revision").GetInt64(), address.GetProperty("warmupDay").GetInt32()));
        var id = address.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(platform, Addresses, Address(1, id, enabled: false))).Status);
        Assert.Equal("version_conflict", await CodeAsync(platform, Addresses, Address(1, id), HttpStatusCode.Conflict));
        Assert.Equal("not_found", await CodeAsync(platform, Addresses, Address(1, Guid.NewGuid()), HttpStatusCode.NotFound));
    }

    // A pod behind a NAT gateway has no fixed local address: mail leaves from whichever the pod has.
    [Fact]
    public async Task Behind_a_translating_gateway_a_sending_address_names_no_local_address()
    {
        await using var host = DirectHost();
        using var platform = await PlatformAsync(host);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(platform, Addresses, Address(0, local: "0.0.0.0"))).Status);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await SendAsync(platform, Addresses, Address(0, publicAddress: "93.184.215.15", local: "::"))).Status);
    }

    [Fact]
    public async Task Direct_delivery_is_enabled_only_after_an_address_passed_and_then_chosen_by_an_organization()
    {
        await using var host = DirectHost();
        using var platform = await PlatformAsync(host);
        var (tenantId, tenant) = await TenantAsync(host, platform, "Tenant one");
        using var _ = tenant;
        var organization = $"{Delivery}/organizations/{tenantId}";
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(platform, Settings, PlatformSettings(1))).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(platform, Addresses, Address(0))).Status);
        Assert.Equal("direct_preflight_required", await CodeAsync(platform, Settings + "/enabled",
            new { enabled = true, expectedRevision = 2 }, HttpStatusCode.Conflict));
        Assert.Equal("direct_unavailable", await CodeAsync(platform, organization,
            new { allowed = new[] { "direct" }, expectedRevision = 0 }, HttpStatusCode.BadRequest));

        await PassChecksAsync();
        var view = await ReadAsync(platform, Settings);
        var check = view.GetProperty("addresses")[0].GetProperty("checks")[0];
        Assert.Equal(("node-1", true, "reverse_dns", "matches"), (check.GetProperty("node").GetString(),
            check.GetProperty("passed").GetBoolean(), check.GetProperty("results")[0].GetProperty("check").GetString(),
            check.GetProperty("results")[0].GetProperty("code").GetString()));
        var (status, saved) = await SendAsync(platform, Settings + "/enabled", new { enabled = true, expectedRevision = 2 });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(saved.GetProperty("enabled").GetBoolean());

        // Nothing is chosen for an organization that has not allowed it, and none is changed by enabling.
        Assert.Equal("transport_not_allowed", await CodeAsync(tenant, Transport, Choice("direct"), HttpStatusCode.Forbidden));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(platform, organization,
            new { allowed = new[] { "platform_relay", "direct" }, expectedRevision = 0 })).Status);
        (status, saved) = await SendAsync(tenant, Transport, Choice("direct"));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(("direct", "selected"), (saved.GetProperty("selected").GetString(), saved.GetProperty("status").GetString()));

        Assert.False((await ReadAsync(platform, organization)).GetProperty("directPaused").GetBoolean());
        (status, saved) = await SendAsync(platform, organization + "/pause", new { paused = true });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(saved.GetProperty("directPaused").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound,
            (await SendAsync(platform, $"{Delivery}/organizations/{Guid.NewGuid()}/pause", new { paused = true })).Status);

        (status, saved) = await SendAsync(platform, Preflight, new { });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(JsonValueKind.String, saved.GetProperty("preflightRequestedAt").ValueKind);
    }

    [Fact]
    public async Task The_organization_sees_and_checks_what_its_sender_domains_need()
    {
        await using var host = DirectHost();
        using var platform = await PlatformAsync(host);
        var (tenantId, tenant) = await TenantAsync(host, platform, "Tenant one");
        using var _ = tenant;
        var domain = Guid.NewGuid();
        await DomainAsync(tenantId, domain, "mail.test");

        var view = await ReadAsync(tenant, Readiness);
        Assert.Equal(JsonValueKind.Null, view.GetProperty("bounceHost").ValueKind);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(platform, Settings, PlatformSettings(1))).Status);
        view = await ReadAsync(tenant, Readiness);
        var item = Assert.Single(view.GetProperty("domains").EnumerateArray());
        Assert.Equal(("mail.test", false, JsonValueKind.Null), (item.GetProperty("domain").GetString(),
            item.GetProperty("ready").GetBoolean(), item.GetProperty("checkedAt").ValueKind));
        Assert.Equal(["return_mx:bounce.mail.test:MX:10 mx.platform.test", "spf:bounce.mail.test:TXT:v=spf1 include:spf.platform.test ~all",
            "dmarc:_dmarc.mail.test:TXT:v=DMARC1; p=none"], item.GetProperty("records").EnumerateArray().Select(x =>
                string.Join(':', x.GetProperty("id").GetString(), x.GetProperty("name").GetString(),
                    x.GetProperty("type").GetString(), x.GetProperty("value").GetString())));

        var check = $"{Readiness}/{domain}/check";
        var (status, checkedView) = await SendAsync(tenant, check, new { });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["return_mx", "spf", "dmarc"], checkedView.GetProperty("domains")[0].GetProperty("missing")
            .EnumerateArray().Select(x => x.GetString()!));

        dns.Published[("bounce.mail.test", DnsRecordType.Mx)] = new("mx.platform.test", 300, 10);
        dns.Published[("bounce.mail.test", DnsRecordType.Txt)] = new("v=spf1 include:spf.platform.test -all", 300);
        dns.Published[("_dmarc.mail.test", DnsRecordType.Txt)] = new("v=DMARC1; p=reject", 300);
        (status, checkedView) = await SendAsync(tenant, check, new { });
        Assert.Equal(HttpStatusCode.OK, status);
        item = checkedView.GetProperty("domains")[0];
        Assert.Equal((true, 0, JsonValueKind.String), (item.GetProperty("ready").GetBoolean(),
            item.GetProperty("missing").GetArrayLength(), item.GetProperty("checkedAt").ValueKind));

        // Another organization's domain does not exist for this one.
        var (otherId, other) = await TenantAsync(host, platform, "Tenant two");
        using var __ = other;
        Assert.Empty((await ReadAsync(other, Readiness)).GetProperty("domains").EnumerateArray());
        var lookups = dns.Lookups;
        Assert.Equal("not_found", await CodeAsync(other, check, new { }, HttpStatusCode.NotFound));
        Assert.Equal(lookups, dns.Lookups);
        Assert.NotEqual(tenantId, otherId);
    }

    [Fact]
    public async Task An_unready_sender_domain_is_reported_by_name_and_messages_show_the_encryption_used()
    {
        await using var host = DirectHost();
        using var platform = await PlatformAsync(host);
        var (tenantId, tenant) = await TenantAsync(host, platform, "Tenant one");
        using var _ = tenant;
        var domain = Guid.NewGuid();
        await DomainAsync(tenantId, domain, "mail.test");
        await ExecuteAsync($"""
            UPDATE email_direct_settings SET enabled=true;
            INSERT INTO email_transport_policies(tenant_id,allow_platform_relay,allow_tenant_relay,allow_direct,revision)
                VALUES ('{tenantId}',true,true,true,1);
            INSERT INTO email_transport_configurations(tenant_id,selected_kind) VALUES ('{tenantId}',3)
            """);

        Assert.Equal("sender_domain_not_ready", await CodeAsync(tenant, Messages + "/test",
            new { senderId = domain, recipient = "owner@example.org" }, HttpStatusCode.Conflict));
        var (status, created) = await SendAsync(tenant, "/api/admin/email/templates", new { name = "Welcome" });
        Assert.Equal(HttpStatusCode.Created, status);
        var template = created.GetProperty("id").GetGuid();
        var (draftStatus, _) = await SendAsync(tenant, $"/api/admin/email/templates/{template}/draft", new { expectedRevision = 0 });
        Assert.True(draftStatus is HttpStatusCode.OK or HttpStatusCode.Created);
        var revision = (await ReadAsync(tenant, $"/api/admin/email/templates/{template}/versions/1")).GetProperty("revision").GetInt64();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(tenant, $"/api/admin/email/templates/{template}/draft/save",
            new { expectedRevision = revision, subject = "Hi", htmlBody = "<p>Hi</p>" })).Status);
        Assert.Equal("sender_domain_not_ready", await CodeAsync(tenant, $"/api/admin/email/templates/{template}/test-send",
            new { version = 1, senderId = domain, recipient = "owner@example.org", variables = new { }, requestId = Guid.NewGuid() },
            HttpStatusCode.Conflict));

        await ExecuteAsync($"""
            INSERT INTO email_sender_readiness(tenant_id,domain_id,checked_at,checks_revision)
                SELECT '{tenantId}','{domain}',clock_timestamp(),checks_revision FROM email_direct_settings
            """);
        var (accepted, body) = await SendAsync(tenant, Messages + "/test", new { senderId = domain, recipient = "owner@example.org" });
        Assert.Equal(HttpStatusCode.Accepted, accepted);
        var message = body.GetProperty("id").GetGuid();
        await ExecuteAsync("UPDATE email_outbox_deliveries SET tls='verified'");
        var view = await ReadAsync(tenant, $"{Messages}/{message}");
        Assert.Equal("verified", view.GetProperty("recipients")[0].GetProperty("tls").GetString());
        Assert.Equal("verified", view.GetProperty("deliveries")[0].GetProperty("tls").GetString());
    }
}
