using System.Net;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class DnsConnectionHttpTests : DnsProvisioningFixture
{
    private const string Secret = "synthetic~client-secret.value";

    private async Task<string> TextAsync(string sql)
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql, db);
        return (await command.ExecuteScalarAsync())?.ToString() ?? "";
    }

    [Fact]
    public async Task Provisioning_is_disabled_unless_the_operator_enables_it()
    {
        await using var host = ProvisioningHost(new()
        {
            ["EmailDns:Provisioning:Enabled"] = null, ["EmailDns:Provisioning:AzureDns:Enabled"] = null
        });
        using var browser = await PlatformAsync(host);
        await RegisterAsync(browser);
        var view = await ReadAsync(browser, Connections);
        Assert.False(view.GetProperty("azureDns").GetProperty("enabled").GetBoolean());
        Assert.Empty(view.GetProperty("connections").EnumerateArray());
        Refused(await PostJsonAsync(browser, Connections, ServicePrincipal(Secret)), HttpStatusCode.NotFound, "feature_disabled");
        Refused(await PostJsonAsync(browser, Connections + "/" + Guid.NewGuid() + "/check", new { }), HttpStatusCode.NotFound, "feature_disabled");
        Assert.Empty(azure.Requests);
    }

    [Theory]
    [InlineData("EmailDns:Provisioning:Enabled")]
    [InlineData("EmailDns:Provisioning:AzureDns:Enabled")]
    public async Task Each_switch_is_needed(string flag)
    {
        await using var host = ProvisioningHost(new() { [flag] = "false" });
        using var browser = await PlatformAsync(host);
        await RegisterAsync(browser);
        Refused(await PostJsonAsync(browser, Connections, ServicePrincipal(Secret)), HttpStatusCode.NotFound, "feature_disabled");
        Assert.Empty(azure.Requests);
    }

    [Fact]
    public async Task Service_records_are_one_of_the_types_an_administrator_can_consent_to()
    {
        azure.Secret = Secret;
        await using var host = ProvisioningHost();
        using var browser = await PlatformAsync(host);
        await RegisterAsync(browser);

        var created = await CreateAsync(browser, ServicePrincipal(Secret, types: ["TXT", "MX", "SRV"]));

        Assert.Equal(["TXT", "MX", "SRV"], created.GetProperty("recordTypes").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["TXT", "MX", "SRV"], Assert.Single((await ReadAsync(browser, Connections)).GetProperty("connections")
            .EnumerateArray()).GetProperty("recordTypes").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public async Task A_connection_is_saved_after_consent_and_its_secret_never_comes_back()
    {
        azure.Secret = Secret;
        await using var host = ProvisioningHost();
        using var browser = await PlatformAsync(host);
        await RegisterAsync(browser);
        var view = await ReadAsync(browser, Connections);
        Assert.Equal((Consent, true, true, false), (view.GetProperty("consentVersion").GetString(),
            view.GetProperty("azureDns").GetProperty("servicePrincipal").GetBoolean(),
            view.GetProperty("azureDns").GetProperty("managedIdentity").GetBoolean(),
            view.GetProperty("simulated").GetBoolean()));

        Refused(await PostJsonAsync(browser, Connections, ServicePrincipal(Secret, accepted: false)), HttpStatusCode.BadRequest, "consent_required");
        Refused(await PostJsonAsync(browser, Connections, ServicePrincipal(Secret, consent: "dns-consent-v0")), HttpStatusCode.BadRequest, "consent_required");
        // What was agreed to before service records could be written does not cover the text shown now.
        Refused(await PostJsonAsync(browser, Connections, ServicePrincipal(Secret, consent: "dns-consent-v1")), HttpStatusCode.BadRequest, "consent_required");
        Assert.Empty(azure.Requests);

        var created = await CreateAsync(browser, ServicePrincipal(Secret));
        Assert.Equal(("azure_dns", "service_principal", Zone, "active", "success"), (created.GetProperty("provider").GetString(),
            created.GetProperty("credential").GetString(), created.GetProperty("zoneName").GetString(),
            created.GetProperty("status").GetString(), created.GetProperty("lastCheck").GetString()));
        Assert.Equal(["TXT", "MX"], created.GetProperty("recordTypes").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains(azure.Requests, x => x.Uri.Host == "login.microsoftonline.com");
        Refused(await PostJsonAsync(browser, Connections, ServicePrincipal(Secret)), HttpStatusCode.Conflict, "already_exists");

        view = await ReadAsync(browser, Connections);
        var listed = Assert.Single(view.GetProperty("connections").EnumerateArray());
        foreach (var text in new[] { created.ToString(), view.ToString(), logs.Text,
            await TextAsync("SELECT string_agg(row_to_json(c)::text, ' ') FROM email_dns_connections c"),
            await TextAsync("SELECT string_agg(row_to_json(a)::text, ' ') FROM email_dns_audit a") })
            Assert.DoesNotContain(Secret, text);
        Assert.DoesNotContain(FakeAzureDns.Token, logs.Text);
        Assert.False(listed.TryGetProperty("clientSecret", out _));
        Assert.Equal("1", await TextAsync("SELECT count(*) FROM email_dns_consents WHERE consent_version='dns-consent-v2'"));
    }

    [Fact]
    public async Task A_zone_unrelated_to_the_organization_and_bad_input_are_refused_without_calling_the_provider()
    {
        await using var host = ProvisioningHost();
        using var browser = await PlatformAsync(host);
        Refused(await PostJsonAsync(browser, Connections, ServicePrincipal(Secret)), HttpStatusCode.BadRequest, "dns_zone_unrelated");
        await RegisterAsync(browser);
        foreach (var other in new[] { "another.com", "deep.mail.rystem.com", "system.com" })
            Refused(await PostJsonAsync(browser, Connections, ServicePrincipal(Secret, Resource[..^Zone.Length] + other)),
                HttpStatusCode.BadRequest, "dns_zone_unrelated");
        foreach (var request in new object[]
        {
            ServicePrincipal(Secret, "/subscriptions/x/dnsZones/rystem.com"),
            ServicePrincipal(Secret, Resource.Replace("dnsZones", "privateDnsZones")),
            ServicePrincipal(Secret, types: []), ServicePrincipal(Secret, types: ["TXT", "A"]), ServicePrincipal(Secret, types: ["TXT", "TXT"]),
            ServicePrincipal(""), ServicePrincipal(new string('s', 600)), ServicePrincipal("with\nnewline"), new { }
        })
            Refused(await PostJsonAsync(browser, Connections, request), HttpStatusCode.BadRequest, "invalid_request");
        Assert.Empty(azure.Requests);
    }

    [Fact]
    public async Task A_failed_access_check_leaves_an_unusable_connection_that_a_new_secret_repairs()
    {
        azure.Secret = "the-right-secret-value";
        await using var host = ProvisioningHost();
        using var browser = await PlatformAsync(host);
        await RegisterAsync(browser);
        var created = await CreateAsync(browser, ServicePrincipal(Secret));
        Assert.Equal(("check_failed", "unauthorized"), (created.GetProperty("status").GetString(), created.GetProperty("lastCheck").GetString()));
        var path = Connections + "/" + created.GetProperty("id").GetGuid();

        var (status, checkedAgain) = await PostJsonAsync(browser, path + "/check", new { });
        Assert.Equal((HttpStatusCode.OK, "check_failed"), (status, checkedAgain.GetProperty("status").GetString()));
        (status, var repaired) = await PostJsonAsync(browser, path + "/credential", new { clientSecret = "the-right-secret-value" });
        Assert.Equal((HttpStatusCode.OK, "active"), (status, repaired.GetProperty("status").GetString()));
        azure.Fail(ZoneFault.ZoneNotFound);
        (_, checkedAgain) = await PostJsonAsync(browser, path + "/check", new { });
        Assert.Equal(("check_failed", "zone_not_found"),
            (checkedAgain.GetProperty("status").GetString(), checkedAgain.GetProperty("lastCheck").GetString()));
    }

    [Fact]
    public async Task Revocation_erases_the_secret_and_another_organization_sees_nothing()
    {
        azure.Secret = Secret;
        await using var host = ProvisioningHost();
        using var platform = await PlatformAsync(host);
        var (_, other) = await TenantAsync(host, platform, "Other");
        using (other)
        {
            await RegisterAsync(platform);
            var created = await CreateAsync(platform, ServicePrincipal(Secret));
            var path = Connections + "/" + created.GetProperty("id").GetGuid();
            Assert.Empty((await ReadAsync(other, Connections)).GetProperty("connections").EnumerateArray());
            foreach (var action in new[] { "/check", "/revoke" })
                Refused(await PostJsonAsync(other, path + action, new { }), HttpStatusCode.NotFound, "not_found");
            Refused(await PostJsonAsync(other, path + "/credential", new { clientSecret = "other-secret" }), HttpStatusCode.NotFound, "not_found");

            Assert.Equal(HttpStatusCode.NoContent, (await PostJsonAsync(platform, path + "/revoke", new { })).Status);
            var listed = Assert.Single((await ReadAsync(platform, Connections)).GetProperty("connections").EnumerateArray());
            Assert.Equal("revoked", listed.GetProperty("status").GetString());
            Assert.Equal("0", await TextAsync("SELECT count(*) FROM email_dns_connections WHERE secret_envelope IS NOT NULL"));
            var requests = azure.Requests.Count;
            Refused(await PostJsonAsync(platform, path + "/check", new { }), HttpStatusCode.Conflict, "conflict");
            Refused(await PostJsonAsync(platform, path + "/credential", new { clientSecret = Secret }), HttpStatusCode.Conflict, "conflict");
            Assert.Equal(requests, azure.Requests.Count);
        }
    }

    [Fact]
    public async Task A_managed_identity_needs_a_zone_assigned_to_the_organization()
    {
        await using var host = ProvisioningHost();
        using var browser = await PlatformAsync(host);
        await RegisterAsync(browser);
        Refused(await PostJsonAsync(browser, Connections, ManagedIdentity()), HttpStatusCode.Forbidden, "dns_zone_not_assigned");
        Assert.Empty(azure.Requests);
    }

    [Fact]
    public async Task Provider_calls_are_budgeted()
    {
        azure.Secret = Secret;
        await using var host = ProvisioningHost();
        using var browser = await PlatformAsync(host);
        await RegisterAsync(browser);
        var created = await CreateAsync(browser, ServicePrincipal(Secret));
        var path = Connections + "/" + created.GetProperty("id").GetGuid() + "/check";
        var statuses = new List<HttpStatusCode>();
        for (var call = 0; call < 30; call++) statuses.Add((await PostJsonAsync(browser, path, new { })).Status);
        Assert.Equal(29, statuses.Count(x => x == HttpStatusCode.OK));
        using var refused = await browser.SendAsync(HttpMethod.Post, path, new { });
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(60), refused.Headers.RetryAfter!.Delta);
    }

    [Fact]
    public async Task Without_a_wrapping_key_only_a_managed_identity_is_offered()
    {
        await using var host = ProvisioningHost(new()
        {
            ["EmailDns:Provisioning:WrappingKeyId"] = null, ["EmailDns:Provisioning:WrappingKeyBase64"] = null
        });
        using var browser = await PlatformAsync(host);
        await RegisterAsync(browser);
        Assert.False((await ReadAsync(browser, Connections)).GetProperty("azureDns").GetProperty("servicePrincipal").GetBoolean());
        Refused(await PostJsonAsync(browser, Connections, ServicePrincipal(Secret)), HttpStatusCode.NotFound, "feature_disabled");
    }

    [Theory]
    [InlineData("EmailDns:Provisioning:WrappingKeyBase64", "not-base64")]
    [InlineData("EmailDns:Provisioning:WrappingKeyId", null)]
    [InlineData("EmailDns:Provisioning:AzureDns:ManagedIdentityClientId", "not-a-guid")]
    [InlineData("EmailDkim:WrappingKeyBase64", "ZGVmZ2hpamtsbW5vcHFyc3R1dnd4eXp7fH1+f4CBgoM=")]
    [InlineData("EmailDelivery:CredentialKey", "ZGVmZ2hpamtsbW5vcHFyc3R1dnd4eXp7fH1+f4CBgoM=")]
    public void Unusable_settings_stop_the_host(string key, string? value)
    {
        var changes = new Dictionary<string, string?> { [key] = value };
        if (key == "EmailDkim:WrappingKeyBase64") { changes["EmailDkim:Enabled"] = "true"; changes["EmailDkim:WrappingKeyId"] = "dkim"; }
        Assert.ThrowsAny<InvalidOperationException>(() => ProvisioningHost(changes).CreateClient());
    }
}
