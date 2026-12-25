using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Rystem.CommunicationServices.Tests.Mail;

public sealed class TransportAdminHttpTests : TransportFixture
{
    [Fact]
    public async Task Only_the_right_administrator_with_a_csrf_token_reaches_transport_settings()
    {
        await using var host = Host();
        using var anonymous = new TestBrowser(host, "203.0.113.9");
        using var platform = await PlatformAsync(host);
        var (tenantId, tenant) = await TenantAsync(host, platform, "Tenant one");
        using var _ = tenant;
        var organization = $"{Delivery}/organizations/{tenantId}";
        foreach (var path in new[] { Transport, organization, PlatformRelay })
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.SendAsync(HttpMethod.Get, path)).StatusCode);
        foreach (var path in new[] { organization, PlatformRelay })
            Assert.Equal(HttpStatusCode.Forbidden, (await tenant.SendAsync(HttpMethod.Get, path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, await tenant.PostAsync(organization, new { allowed = new[] { "platform_relay" }, expectedRevision = 0 }));
        Assert.Equal(HttpStatusCode.Forbidden, await tenant.PostAsync(PlatformRelay + "/test", new { }));

        using var raw = Client(host);
        Assert.Equal(HttpStatusCode.OK, (await Login(raw, Replacement)).StatusCode);
        foreach (var path in new[] { Transport, Transport + "/test", organization, PlatformRelay, PlatformRelay + "/test" })
        {
            using var response = await raw.PostAsync(path, new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("csrf_invalid", await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task A_relay_password_is_stored_encrypted_and_never_returned()
    {
        await using var host = Host();
        using var platform = await PlatformAsync(host);
        var (tenantId, tenant) = await TenantAsync(host, platform, "Tenant one");
        using var _ = tenant;

        var view = await ReadAsync(tenant, Transport);
        Assert.Equal(JsonValueKind.Null, view.GetProperty("selected").ValueKind);
        Assert.Equal("not_configured", view.GetProperty("status").GetString());
        Assert.Equal(["platform_relay", "tenant_relay"], view.GetProperty("allowed").EnumerateArray().Select(x => x.GetString()!));
        Assert.Equal((0L, 120, "sender"), (view.GetProperty("revision").GetInt64(),
            view.GetProperty("retryWindowHours").GetInt32(), view.GetProperty("returnPathMode").GetString()));

        var (status, saved) = await SendAsync(tenant, Transport, Choice("tenant_relay", Relay()));
        Assert.Equal(HttpStatusCode.OK, status);
        foreach (var answer in new[] { saved, await ReadAsync(tenant, Transport) })
        {
            Assert.Equal(("tenant_relay", "selected", 1L), (answer.GetProperty("selected").GetString(),
                answer.GetProperty("status").GetString(), answer.GetProperty("revision").GetInt64()));
            var relay = answer.GetProperty("relay");
            Assert.Equal(("smtp.example.com", 587, "starttls", "relay-user", true), (relay.GetProperty("host").GetString(),
                relay.GetProperty("port").GetInt32(), relay.GetProperty("tls").GetString(),
                relay.GetProperty("username").GetString(), relay.GetProperty("passwordSet").GetBoolean()));
            Assert.DoesNotContain("synthetic-relay-password", answer.GetRawText(), StringComparison.Ordinal);
        }
        var stored = (byte[])(await ScalarAsync($"SELECT relay_secret FROM email_transport_configurations WHERE tenant_id='{tenantId}'"))!;
        Assert.DoesNotContain("synthetic-relay-password", Encoding.UTF8.GetString(stored), StringComparison.Ordinal);
        Assert.Equal("relay-test-v1", await ScalarAsync($"SELECT relay_key_id FROM email_transport_configurations WHERE tenant_id='{tenantId}'"));
        var audit = (string)(await ScalarAsync($"SELECT string_agg(a::text, '|') FROM email_transport_audit a WHERE tenant_id='{tenantId}'"))!;
        Assert.Contains("transport.saved", audit);
        foreach (var secret in new[] { "synthetic-relay-password", "relay-user", "smtp.example.com" })
            Assert.DoesNotContain(secret, audit, StringComparison.Ordinal);

        // Unchanged destination and user keep the stored password; any change of them needs it again.
        (status, saved) = await SendAsync(tenant, Transport, Choice("tenant_relay", Relay(password: null), 1));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(saved.GetProperty("relay").GetProperty("passwordSet").GetBoolean());
        foreach (var changed in new[] { Relay(port: 465, password: null), Relay(tls: "implicit", password: null),
            Relay(username: "other-user", password: null), Relay(host: "relay.example.net", password: null) })
            Assert.Equal("relay_password_required", await CodeAsync(tenant, Transport, Choice("tenant_relay", changed, 2), HttpStatusCode.BadRequest));
        Assert.Equal("version_conflict", await CodeAsync(tenant, Transport, Choice("platform_relay", null, 1), HttpStatusCode.Conflict));
        // Another selection keeps the saved relay for later.
        (status, saved) = await SendAsync(tenant, Transport, Choice("platform_relay", null, 2, 24));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(("platform_relay", 24, "smtp.example.com"), (saved.GetProperty("selected").GetString(),
            saved.GetProperty("retryWindowHours").GetInt32(), saved.GetProperty("relay").GetProperty("host").GetString()));

        // Another organization sees nothing of it.
        var (_, other) = await TenantAsync(host, platform, "Tenant two");
        using var __ = other;
        var second = await ReadAsync(other, Transport);
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (second.GetProperty("selected").ValueKind, second.GetProperty("relay").ValueKind));
    }

    [Theory]
    [InlineData("10.0.0.1", 587, "relay_address_not_allowed")]
    [InlineData("127.0.0.1", 587, "relay_address_not_allowed")]
    [InlineData("rebound.example.com", 587, "relay_address_not_allowed")]
    [InlineData("localhost", 587, "relay_host_invalid")]
    [InlineData("smtp.example.com", 25, "relay_port_not_allowed")]
    public async Task A_tenant_relay_may_not_point_inside(string host, int port, string code)
    {
        await using var application = Host();
        using var platform = await PlatformAsync(application);
        Assert.Equal(code, await CodeAsync(platform, Transport, Choice("tenant_relay", Relay(host, port)), HttpStatusCode.BadRequest));
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM email_transport_configurations WHERE relay_host IS NOT NULL"));
    }

    [Fact]
    public async Task Only_allowed_and_available_choices_are_saved()
    {
        await using var host = Host();
        using var platform = await PlatformAsync(host);
        var (tenantId, tenant) = await TenantAsync(host, platform, "Tenant one");
        using var _ = tenant;
        Assert.Equal("transport_not_allowed", await CodeAsync(tenant, Transport, Choice("direct"), HttpStatusCode.Forbidden));
        Assert.Equal("relay_required", await CodeAsync(tenant, Transport, Choice("tenant_relay"), HttpStatusCode.BadRequest));
        Assert.Equal("return_path_unavailable", await CodeAsync(tenant, Transport,
            Choice("platform_relay", returnPathMode: "aligned"), HttpStatusCode.BadRequest));
        foreach (var invalid in new object[] { Choice("Platform_Relay"), Choice("platform_relay", retryWindowHours: 0),
            Choice("platform_relay", retryWindowHours: 121), Choice("tenant_relay", Relay(tls: "none")),
            Choice("tenant_relay", Relay(username: "")), Choice("tenant_relay", Relay(password: "a\nb")),
            new { selected = "platform_relay", expectedRevision = 0, extra = 1 } })
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(tenant, Transport, invalid)).Status);

        var organization = $"{Delivery}/organizations/{tenantId}";
        var policy = await ReadAsync(platform, organization);
        Assert.Equal((0L, JsonValueKind.Null), (policy.GetProperty("revision").GetInt64(), policy.GetProperty("selected").ValueKind));
        Assert.Equal("direct_unavailable", await CodeAsync(platform, organization,
            new { allowed = new[] { "direct" }, expectedRevision = 0 }, HttpStatusCode.BadRequest));
        var (status, saved) = await SendAsync(platform, organization, new { allowed = new[] { "platform_relay" }, expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["platform_relay"], saved.GetProperty("allowed").EnumerateArray().Select(x => x.GetString()!));
        Assert.Equal("version_conflict", await CodeAsync(platform, organization,
            new { allowed = new[] { "platform_relay" }, expectedRevision = 0 }, HttpStatusCode.Conflict));
        Assert.Equal("transport_not_allowed", await CodeAsync(tenant, Transport, Choice("tenant_relay", Relay()), HttpStatusCode.Forbidden));

        // A withdrawn kind stays selected and is reported; nothing else is chosen in its place.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(tenant, Transport, Choice("platform_relay"))).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(platform, organization, new { allowed = Array.Empty<string>(), expectedRevision = 1 })).Status);
        var view = await ReadAsync(tenant, Transport);
        Assert.Equal(("platform_relay", "not_allowed"), (view.GetProperty("selected").GetString(), view.GetProperty("status").GetString()));
        using var missing = await platform.SendAsync(HttpMethod.Get, $"{Delivery}/organizations/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(2L, await ScalarAsync($"SELECT count(*) FROM email_transport_audit WHERE tenant_id='{tenantId}' AND action='policy.saved'"));
    }

    [Fact]
    public async Task Saving_a_password_needs_a_credential_key()
    {
        await using var host = Host(new() { ["EmailDelivery:CredentialKeyId"] = null, ["EmailDelivery:CredentialKey"] = null });
        using var platform = await PlatformAsync(host);
        Assert.Equal("feature_disabled", await CodeAsync(platform, Transport, Choice("tenant_relay", Relay()), HttpStatusCode.Conflict));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(platform, Transport, Choice("platform_relay"))).Status);
    }

    [Fact]
    public async Task The_connection_test_stops_after_authentication_and_reports_fixed_results()
    {
        await using var peer = new FakeSmtpPeer();
        await using var host = Host(Lab, peer.Trust);
        using var platform = await PlatformAsync(host);
        Assert.Equal("not_configured", await TestAsync(platform, Transport));

        var revision = 0L;
        async Task SaveAsync(string name, int port, string tls = "starttls") =>
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(platform, Transport,
                Choice("tenant_relay", Relay(name, port, tls), revision++))).Status);

        await SaveAsync("relay.lab.test", peer.Port);
        // The certificate is for localhost and 127.0.0.1, so this name is refused.
        Assert.Equal("tls_failed", await TestAsync(platform, Transport));
        await SaveAsync("localhost", peer.Port);
        Assert.Equal("ok", await TestAsync(platform, Transport));
        Assert.Contains(peer.Commands, x => x.StartsWith("AUTH ", StringComparison.Ordinal));
        Assert.DoesNotContain(peer.Commands, x => x.StartsWith("MAIL", StringComparison.OrdinalIgnoreCase));
        peer.Replies["AUTH"] = "535 5.7.8 Authentication credentials invalid";
        Assert.Equal("authentication_failed", await TestAsync(platform, Transport));
        peer.Replies.Remove("AUTH");
        peer.OfferStartTls = false;
        Assert.Equal("tls_failed", await TestAsync(platform, Transport));

        // Five tests a minute; the sixth is refused before any connection.
        var connections = peer.Connections;
        using var limited = await platform.SendAsync(HttpMethod.Post, Transport + "/test", new { });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(connections, peer.Connections);
        Assert.True(await ScalarAsync("SELECT count(*) FROM email_transport_audit WHERE action='transport.tested'") is > 0L);
    }

    [Fact]
    public async Task A_relay_that_resolves_inside_is_never_contacted()
    {
        await using var peer = new FakeSmtpPeer(implicitTls: true);
        resolver.Records["moved.example.com"] = ["93.184.215.14"];
        await using var host = Host(trust: peer.Trust);
        using var platform = await PlatformAsync(host);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(platform, Transport,
            Choice("tenant_relay", Relay("moved.example.com", 465, "implicit")))).Status);
        // The name now points inside.
        resolver.Records["moved.example.com"] = ["127.0.0.1"];
        Assert.Equal("address_not_allowed", await TestAsync(platform, Transport));
        resolver.Records["moved.example.com"] = [];
        Assert.Equal("dns_failed", await TestAsync(platform, Transport));
        Assert.Equal(0, peer.Connections);
    }

    [Fact]
    public async Task The_platform_relay_is_saved_and_tested_in_the_portal()
    {
        await using var peer = new FakeSmtpPeer(implicitTls: true);
        await using var strict = Host(trust: peer.Trust);
        using var platform = await PlatformAsync(strict);
        var view = await ReadAsync(platform, PlatformRelay);
        Assert.Equal((JsonValueKind.Null, 0L, "deployment"), (view.GetProperty("relay").ValueKind,
            view.GetProperty("revision").GetInt64(), view.GetProperty("source").GetString()));
        Assert.Equal("not_configured", await TestAsync(platform, PlatformRelay));
        object Saved(string name, string? password = "platform-relay-secret", long revision = 0, int? port = null) =>
            new { host = name, port = port ?? peer.Port, tls = "implicit", username = "platform", password, returnPathMode = "sender", expectedRevision = revision };
        foreach (var inside in new[] { Saved("127.0.0.1"), Saved("relay.lab.test") })
            Assert.Equal("relay_address_not_allowed", await CodeAsync(platform, PlatformRelay, inside, HttpStatusCode.BadRequest));

        await using var permitted = Host(new() { ["EmailDelivery:AllowPrivatePlatformRelay"] = "true" }, peer.Trust);
        using var operatorBrowser = await PlatformAsync(permitted);
        var (status, saved) = await SendAsync(operatorBrowser, PlatformRelay, Saved("localhost"));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(("portal", 1L, true), (saved.GetProperty("source").GetString(), saved.GetProperty("revision").GetInt64(),
            saved.GetProperty("relay").GetProperty("passwordSet").GetBoolean()));
        Assert.DoesNotContain("platform-relay-secret", saved.GetRawText(), StringComparison.Ordinal);
        Assert.Equal("ok", await TestAsync(operatorBrowser, PlatformRelay));
        Assert.Equal("relay_password_required", await CodeAsync(operatorBrowser, PlatformRelay,
            Saved("localhost", null, 1, 465), HttpStatusCode.BadRequest));
        Assert.Equal("version_conflict", await CodeAsync(operatorBrowser, PlatformRelay, Saved("localhost", revision: 0), HttpStatusCode.Conflict));
        var audit = (string)(await ScalarAsync("SELECT string_agg(a::text, '|') FROM email_transport_audit a WHERE action LIKE 'platform_relay.%'"))!;
        Assert.DoesNotContain("platform-relay-secret", audit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_aligned_return_path_needs_the_platform_bounce_host()
    {
        await using var host = Host();
        using var platform = await PlatformAsync(host);
        object Aligned(long revision) => new
        {
            host = "smtp.example.com", port = 587, tls = "starttls", username = "platform",
            password = "platform-relay-secret", returnPathMode = "aligned", expectedRevision = revision
        };
        Assert.Equal("return_path_unavailable", await CodeAsync(platform, PlatformRelay, Aligned(0), HttpStatusCode.BadRequest));

        await ExecuteAsync("UPDATE email_direct_settings SET bounce_host='mx.platform.test'");

        var (status, saved) = await SendAsync(platform, PlatformRelay, Aligned(0));
        Assert.Equal((HttpStatusCode.OK, "aligned"), (status, saved.GetProperty("returnPathMode").GetString()));
        var (tenantStatus, tenant) = await SendAsync(platform, Transport, Choice("platform_relay", returnPathMode: "aligned"));
        Assert.Equal((HttpStatusCode.OK, "aligned"), (tenantStatus, tenant.GetProperty("returnPathMode").GetString()));
    }

    private static async Task<string?> TestAsync(TestBrowser browser, string path)
    {
        var (status, body) = await SendAsync(browser, path + "/test", new { });
        Assert.Equal(HttpStatusCode.OK, status);
        return body.GetProperty("result").GetString();
    }
}
