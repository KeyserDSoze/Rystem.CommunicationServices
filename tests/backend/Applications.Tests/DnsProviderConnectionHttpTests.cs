using System.Net;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>Connections to Cloudflare, Route 53 and Google Cloud DNS through the administration API.</summary>
[Collection("DKIM signing")]
public sealed class DnsProviderConnectionHttpTests : DnsProvisioningFixture
{
    private async Task<string> RowsAsync()
    {
        await using var db = new NpgsqlConnection(ScopedConnection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT concat((SELECT string_agg(row_to_json(c)::text, ' ') FROM email_dns_connections c), " +
            "(SELECT string_agg(row_to_json(n)::text, ' ') FROM email_dns_consents n), " +
            "(SELECT string_agg(row_to_json(a)::text, ' ') FROM email_dns_audit a))", db);
        return (await command.ExecuteScalarAsync())!.ToString()!;
    }

    private int Calls => cloudflare.Requests.Count + route53.Requests.Count + google.Requests.Count;

    private static string[] Secrets(string provider) => provider switch
    {
        "cloudflare" => [FakeCloudflare.Token],
        "route53" => [FakeRoute53.SecretKey],
        _ => [FakeGoogleCloudDns.PrivateKey.Split('\n')[1].Trim(), FakeGoogleCloudDns.Token]
    };

    [Theory]
    [InlineData("cloudflare", "cloudflare")]
    [InlineData("route53", "route53")]
    [InlineData("google_cloud_dns", "googleCloudDns")]
    public async Task A_provider_is_off_until_the_operator_enables_it(string provider, string name)
    {
        await using var host = ProvisioningHost();
        using var browser = await PlatformAsync(host);
        await RegisterAsync(browser);
        var view = await ReadAsync(browser, Connections);
        Assert.False(view.GetProperty("providers").GetProperty(name).GetBoolean());
        Refused(await PostJsonAsync(browser, Connections, ProviderConnection(provider)), HttpStatusCode.NotFound, "feature_disabled");
        Assert.Equal(0, Calls);
    }

    [Theory]
    [InlineData("cloudflare", "cloudflare", "api_token")]
    [InlineData("route53", "route53", "access_key")]
    [InlineData("google_cloud_dns", "googleCloudDns", "service_account")]
    public async Task A_connection_is_checked_and_saved_and_its_credential_never_comes_back(string provider, string name, string kind)
    {
        await using var host = ProvisioningHost(OtherProviders);
        using var browser = await PlatformAsync(host);
        await RegisterAsync(browser);
        var view = await ReadAsync(browser, Connections);
        Assert.True(view.GetProperty("providers").GetProperty(name).GetBoolean());

        var request = ProviderConnection(provider);
        var created = await CreateAsync(browser, request);
        Assert.Equal((provider, kind, Zone, "active", "success", (string)request["zoneResourceId"]!),
            (created.GetProperty("provider").GetString(), created.GetProperty("credential").GetString(),
                created.GetProperty("zoneName").GetString(), created.GetProperty("status").GetString(),
                created.GetProperty("lastCheck").GetString(), created.GetProperty("zoneResourceId").GetString()));
        Assert.True(Calls > 0);
        var checkedAgain = await PostJsonAsync(browser, Connections + "/" + created.GetProperty("id").GetGuid() + "/check", new { });
        Assert.Equal((HttpStatusCode.OK, "active"), (checkedAgain.Status, checkedAgain.Body.GetProperty("status").GetString()));

        view = await ReadAsync(browser, Connections);
        foreach (var text in new[] { created.ToString(), view.ToString(), checkedAgain.Body.ToString(), logs.Text, await RowsAsync() })
            foreach (var secret in Secrets(provider))
                Assert.DoesNotContain(secret, text);
    }

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef01234")]
    [InlineData("cfk_SyntheticGlobalKeySyntheticGlobalKey0123456789")]
    public async Task The_cloudflare_global_key_is_refused_by_name(string key)
    {
        await using var host = ProvisioningHost(OtherProviders);
        using var browser = await PlatformAsync(host);
        await RegisterAsync(browser);
        var request = ProviderConnection("cloudflare");
        request["apiToken"] = key;
        Refused(await PostJsonAsync(browser, Connections, request), HttpStatusCode.BadRequest, "dns_account_credential");
        Assert.Equal(0, Calls);
    }

    [Theory]
    [InlineData("cloudflare", "credential", "service_principal")]
    [InlineData("cloudflare", "apiToken", "has a space")]
    [InlineData("cloudflare", "apiToken", null)]
    [InlineData("cloudflare", "clientSecret", "as-well")]
    [InlineData("cloudflare", "zoneResourceId", Route53Resource)]
    [InlineData("route53", "accessKeyId", "ASIAEXAMPLEEXAMPLE00")]
    [InlineData("route53", "secretAccessKey", null)]
    [InlineData("route53", "apiToken", "as-well")]
    [InlineData("google_cloud_dns", "serviceAccountKey", "{\"type\":\"authorized_user\"}")]
    [InlineData("google_cloud_dns", "serviceAccountKey", null)]
    [InlineData("google_cloud_dns", "credential", "api_token")]
    public async Task Anything_but_the_providers_own_credential_is_refused(string provider, string field, string? value)
    {
        await using var host = ProvisioningHost(OtherProviders);
        using var browser = await PlatformAsync(host);
        await RegisterAsync(browser);
        var request = ProviderConnection(provider);
        request[field] = value;
        Refused(await PostJsonAsync(browser, Connections, request), HttpStatusCode.BadRequest, "invalid_request");
        Assert.Equal(0, Calls);
    }

    [Fact]
    public async Task A_credential_can_be_replaced_and_is_erased_when_revoked()
    {
        await using var host = ProvisioningHost(OtherProviders);
        using var browser = await PlatformAsync(host);
        await RegisterAsync(browser);
        var id = (await CreateAsync(browser, ProviderConnection("cloudflare"))).GetProperty("id").GetGuid();
        var path = Connections + "/" + id;

        var wrong = await PostJsonAsync(browser, path + "/credential", new { apiToken = "cfut_" + new string('w', 48) });
        Assert.Equal((HttpStatusCode.OK, "check_failed", "unauthorized"), (wrong.Status,
            wrong.Body.GetProperty("status").GetString(), wrong.Body.GetProperty("lastCheck").GetString()));
        Refused(await PostJsonAsync(browser, path + "/credential", new { clientSecret = FakeCloudflare.Token }),
            HttpStatusCode.BadRequest, "invalid_request");
        var right = await PostJsonAsync(browser, path + "/credential", new { apiToken = FakeCloudflare.Token });
        Assert.Equal("active", right.Body.GetProperty("status").GetString());

        using var revoked = await browser.SendAsync(HttpMethod.Post, path + "/revoke", new { });
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
        Assert.Contains("\"secret_envelope\":null", await RowsAsync());
    }
}
