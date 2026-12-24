using System.Net;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>005-AC-20: the platform identity serves only the zone assigned to exactly that organization.</summary>
public sealed class DnsZoneGrantTests : DnsProvisioningFixture
{
    private const string Grants = "/api/admin/platform/dns/zone-grants";

    private static object Grant(Guid organization, string resource = Resource) => new { organizationId = organization, zoneResourceId = resource };

    [Fact]
    public async Task An_assigned_zone_connects_without_a_secret_for_that_organization_only()
    {
        await using var host = ProvisioningHost();
        using var platform = await PlatformAsync(host);
        var (first, one) = await TenantAsync(host, platform, "First");
        var (_, two) = await TenantAsync(host, platform, "Second");
        using (one)
        using (two)
        {
            await RegisterAsync(one);
            await RegisterAsync(two, "other.rystem.com");
            var (status, grant) = await PostJsonAsync(platform, Grants, Grant(first, Resource.Replace("resourceGroups", "resourcegroups")));
            Assert.Equal(HttpStatusCode.Created, status);
            Assert.Equal((first, "First", Resource, Zone), (grant.GetProperty("organizationId").GetGuid(),
                grant.GetProperty("organizationName").GetString(), grant.GetProperty("zoneResourceId").GetString(),
                grant.GetProperty("zoneName").GetString()));

            Refused(await PostJsonAsync(two, Connections, ManagedIdentity()), HttpStatusCode.Forbidden, "dns_zone_not_assigned");
            Refused(await PostJsonAsync(one, Connections, ManagedIdentity(Resource.Replace(FakeAzureDns.ResourceGroup, "other-group"))),
                HttpStatusCode.Forbidden, "dns_zone_not_assigned");
            Assert.Empty(azure.Requests);

            var created = await CreateAsync(one, ManagedIdentity());
            Assert.Equal(("managed_identity", "active"), (created.GetProperty("credential").GetString(), created.GetProperty("status").GetString()));
            Assert.Contains(azure.Requests, x => x.Uri.Host == "169.254.169.254" && x.Uri.Query.Contains(IdentityClientId));
            Assert.DoesNotContain(azure.Requests, x => x.Uri.Host == "login.microsoftonline.com");
            Assert.Null(created.GetProperty("directoryId").GetString());

            // Revoking the assignment stops the connection at its next use.
            var id = grant.GetProperty("id").GetGuid();
            Assert.Equal(HttpStatusCode.NoContent, (await PostJsonAsync(platform, Grants + "/" + id + "/revoke", new { })).Status);
            var requests = azure.Requests.Count;
            Refused(await PostJsonAsync(one, Connections + "/" + created.GetProperty("id").GetGuid() + "/check", new { }),
                HttpStatusCode.Forbidden, "dns_zone_not_assigned");
            Assert.Equal(requests, azure.Requests.Count);
            Assert.Equal(2L, await ScalarAsync($"SELECT count(*) FROM email_dns_audit WHERE tenant_id='{first}' AND actor_tenant_id<>tenant_id AND action LIKE 'zone_grant.%'"));
        }
    }

    [Fact]
    public async Task A_zone_belongs_to_one_organization_at_a_time()
    {
        await using var host = ProvisioningHost();
        using var platform = await PlatformAsync(host);
        var (first, one) = await TenantAsync(host, platform, "First");
        var (second, two) = await TenantAsync(host, platform, "Second");
        using (one)
        using (two)
        {
            var (_, grant) = await PostJsonAsync(platform, Grants, Grant(first));
            Refused(await PostJsonAsync(platform, Grants, Grant(second, Resource.ToUpperInvariant().Replace("/SUBSCRIPTIONS/", "/subscriptions/")
                .Replace("/RESOURCEGROUPS/", "/resourceGroups/").Replace("/PROVIDERS/MICROSOFT.NETWORK/DNSZONES/", "/providers/Microsoft.Network/dnsZones/"))),
                HttpStatusCode.Conflict, "already_exists");
            Assert.Equal(HttpStatusCode.NoContent, (await PostJsonAsync(platform, Grants + "/" + grant.GetProperty("id").GetGuid() + "/revoke", new { })).Status);
            Assert.Equal(HttpStatusCode.Created, (await PostJsonAsync(platform, Grants, Grant(second))).Status);
            var view = await ReadAsync(platform, Grants);
            Assert.True(view.GetProperty("managedIdentity").GetBoolean());
            Assert.Equal([("Second", false), ("First", true)], view.GetProperty("grants").EnumerateArray().Select(x =>
                (x.GetProperty("organizationName").GetString()!, x.GetProperty("revokedAt").ValueKind != JsonValueKind.Null)));
        }
    }

    [Fact]
    public async Task Only_the_platform_administrator_assigns_zones()
    {
        await using var host = ProvisioningHost();
        using var platform = await PlatformAsync(host);
        var (first, one) = await TenantAsync(host, platform, "First");
        using (one)
        {
            using (var list = await one.SendAsync(HttpMethod.Get, Grants)) Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await PostJsonAsync(one, Grants, Grant(first))).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await PostJsonAsync(one, Grants + "/" + Guid.NewGuid() + "/revoke", new { })).Status);
            using var anonymous = new TestBrowser(host, "198.51.100.30");
            using var refused = await anonymous.SendAsync(HttpMethod.Get, Grants);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM email_dns_zone_grants"));
        }
    }

    [Fact]
    public async Task Unusable_assignments_are_refused()
    {
        await using var host = ProvisioningHost();
        using var platform = await PlatformAsync(host);
        var (first, one) = await TenantAsync(host, platform, "First");
        using (one)
        {
            Refused(await PostJsonAsync(platform, Grants, Grant(first, "/subscriptions/x")), HttpStatusCode.BadRequest, "invalid_request");
            Refused(await PostJsonAsync(platform, Grants, new { zoneResourceId = Resource }), HttpStatusCode.BadRequest, "invalid_request");
            Refused(await PostJsonAsync(platform, Grants, Grant(Guid.NewGuid())), HttpStatusCode.NotFound, "not_found");
            Refused(await PostJsonAsync(platform, Grants + "/" + Guid.NewGuid() + "/revoke", new { }), HttpStatusCode.NotFound, "not_found");
        }
        await using var off = ProvisioningHost(new() { ["EmailDns:Provisioning:Enabled"] = "false" });
        using var again = await PlatformAsync(off);
        Refused(await PostJsonAsync(again, Grants, Grant(first)), HttpStatusCode.NotFound, "feature_disabled");
    }
}

public sealed class DnsZoneGrantPersistenceTests : DnsPersistenceFixture
{
    [Theory]
    [InlineData("INSERT INTO email_dns_zone_grants(tenant_id,zone_resource) VALUES (gen_random_uuid(),'x')")]
    [InlineData("UPDATE email_dns_zone_grants SET revoked_at=NULL")]
    [InlineData("DELETE FROM email_dns_zone_grants")]
    public async Task The_tenant_login_cannot_assign_itself_a_zone(string statement)
    {
        var failure = await Assert.ThrowsAsync<PostgresException>(() => AsTenantAsync(tenant, statement));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, failure.SqlState);
    }

    [Fact]
    public async Task The_tenant_login_reads_only_its_own_assignments()
    {
        await ExecuteAsync($"INSERT INTO email_dns_zone_grants(tenant_id,zone_resource,zone_name,created_by) VALUES ('{tenant}','r1','a.test','{admin}')");
        Assert.Equal(1L, await AsTenantAsync(tenant, "SELECT count(*) FROM email_dns_zone_grants"));
        Assert.Equal(0L, await AsTenantAsync(foreignTenant, "SELECT count(*) FROM email_dns_zone_grants"));
        Assert.Equal(0L, await AsTenantAsync(null, "SELECT count(*) FROM email_dns_zone_grants"));
    }
}
