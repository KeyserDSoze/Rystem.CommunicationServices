using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>Preview, apply and progress through the administration API, with the hosted worker on its restricted
/// login and a fake Azure behind it.</summary>
public sealed class DnsPlanHttpTests : DnsProvisioningFixture
{
    private const string Secret = "synthetic~client-secret.value";
    private readonly string worker = "dnsw_" + Guid.NewGuid().ToString("N");

    private sealed class NameServers : IDnsLookup
    {
        public Task<DnsLookupResult> LookupAsync(string name, DnsRecordType type, CancellationToken ct) => Task.FromResult(
            type == DnsRecordType.Ns && name == DnsPlanHttpTests.Zone
                ? new DnsLookupResult(DnsLookupStatus.Ok, [new("ns1.provider.test", 3600)], name, false)
                : new DnsLookupResult(DnsLookupStatus.NxDomain, [], name, false));
    }

    private async Task<string> WorkerConnectionAsync()
    {
        var scoped = new NpgsqlConnectionStringBuilder(ScopedConnection);
        var schema = scoped.SearchPath!;
        var password = Guid.NewGuid().ToString("N");
        await using var root = new NpgsqlConnection(ScopedConnection);
        await root.OpenAsync();
        string? file = null;
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null && file is null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Rystem.CommunicationServices.slnx")))
                file = Path.Combine(directory.FullName, "deploy", "database", "roles", "rystem_dns_provisioning.sql");
        var grants = File.ReadAllText(file!).Replace("SCHEMA rystem ", $"SCHEMA {schema} ").Replace("rystem.", schema + ".")
            .Replace("TO rystem_dns_provisioning", "TO " + worker);
        await using var create = new NpgsqlCommand($"CREATE ROLE {worker} LOGIN PASSWORD '{password}'; {grants}", root);
        await create.ExecuteNonQueryAsync();
        scoped.Username = worker;
        scoped.Password = password;
        return scoped.ConnectionString;
    }

    private sealed class WorkerRole(string connection, string name) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await using var root = new NpgsqlConnection(connection);
            await root.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP OWNED BY {name}; DROP ROLE {name}", root);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private async Task<WebApplicationFactory<Program>> ServingAsync(bool withWorker = true)
    {
        var changes = new Dictionary<string, string?> { ["MailPlatform:SpfInclude"] = "spf.relay.test" };
        if (withWorker)
        {
            // The schema exists once a host has started.
            await using var first = ProvisioningHost();
            using var _ = first.CreateClient();
            changes["ConnectionStrings:PostgresDnsProvisioning"] = await WorkerConnectionAsync();
        }
        return ProvisioningHost(changes).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<IDnsLookup>(new NameServers())));
    }

    private async Task VerifiedAsync(TestBrowser browser)
    {
        await RegisterAsync(browser);
        await ExecuteAsync("UPDATE email_domains SET claimed=true, verified_until=clock_timestamp()+interval '1 hour'");
        await ExecuteAsync("INSERT INTO email_transport_configurations(tenant_id,selected_kind) SELECT id,1 FROM tenants ON CONFLICT DO NOTHING");
    }

    private static async Task<JsonElement> FinishedAsync(TestBrowser browser, string path)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var operation = await ReadAsync(browser, path);
            if (operation.GetProperty("state").GetString() is not ("pending" or "applying")) return operation;
            await Task.Delay(100);
        }
        throw new TimeoutException("The operation did not finish.");
    }

    [Fact]
    public async Task A_preview_is_confirmed_applied_by_the_worker_and_reported()
    {
        azure.Secret = Secret;
        await using var role = new WorkerRole(ScopedConnection, worker);
        await using var host = await ServingAsync();
        using var browser = await PlatformAsync(host);
        await VerifiedAsync(browser);
        var connection = (await CreateAsync(browser, ServicePrincipal(Secret))).GetProperty("id").GetGuid();
        var domain = Domains + "/" + (await ReadAsync(browser, Domains + "?limit=100"))[0].GetProperty("id").GetGuid() + "/dns";

        var (status, plan) = await PostJsonAsync(browser, domain + "/plans", new { connectionId = connection });
        Assert.True(status == HttpStatusCode.Created, $"{status}: {plan}");
        Assert.Equal(JsonValueKind.Null, plan.GetProperty("blocked").ValueKind);
        var changes = plan.GetProperty("changes").EnumerateArray().ToArray();
        Assert.Equal(["create", "create", "create"], changes.Select(x => x.GetProperty("kind").GetString()));
        Assert.Equal(["ownership", "spf", "dmarc"], changes.Select(x => x.GetProperty("purpose").GetString()));
        Assert.DoesNotContain(azure.Requests, x => x.Method is "PUT" or "DELETE");

        var apply = domain + "/plans/" + plan.GetProperty("id").GetGuid() + "/apply";
        (status, var operation) = await PostJsonAsync(browser, apply, new { approvedChangeIds = Array.Empty<Guid>() });
        Assert.Equal((HttpStatusCode.Accepted, "pending"), (status, operation.GetProperty("state").GetString()));
        var id = operation.GetProperty("id").GetGuid();
        (status, var again) = await PostJsonAsync(browser, apply, new { approvedChangeIds = Array.Empty<Guid>() });
        Assert.Equal((HttpStatusCode.OK, id), (status, again.GetProperty("id").GetGuid()));

        operation = await FinishedAsync(browser, domain + "/operations/" + id);
        Assert.Equal("applied", operation.GetProperty("state").GetString());
        Assert.Equal(["applied", "applied", "applied"],
            operation.GetProperty("results").EnumerateArray().Select(x => x.GetProperty("state").GetString()));
        Assert.Equal(3, azure.Requests.Count(x => x.Method == "PUT"));
        Assert.Single((await ReadAsync(browser, domain + "/operations")).EnumerateArray());
        Assert.DoesNotContain(Secret, logs.Text);
        Assert.DoesNotContain(FakeAzureDns.Token, logs.Text);
    }

    [Fact]
    public async Task Another_organization_an_unknown_plan_and_a_disabled_installation_are_refused()
    {
        azure.Secret = Secret;
        await using var host = await ServingAsync(false);
        using var platform = await PlatformAsync(host);
        var (_, other) = await TenantAsync(host, platform, "Other");
        using (other)
        {
            await VerifiedAsync(platform);
            var connection = (await CreateAsync(platform, ServicePrincipal(Secret))).GetProperty("id").GetGuid();
            var domain = Domains + "/" + (await ReadAsync(platform, Domains + "?limit=100"))[0].GetProperty("id").GetGuid() + "/dns";
            var (_, plan) = await PostJsonAsync(platform, domain + "/plans", new { connectionId = connection });
            var apply = domain + "/plans/" + plan.GetProperty("id").GetGuid() + "/apply";
            Refused(await PostJsonAsync(other, domain + "/plans", new { connectionId = connection }), HttpStatusCode.NotFound, "not_found");
            Refused(await PostJsonAsync(other, apply, new { approvedChangeIds = Array.Empty<Guid>() }), HttpStatusCode.NotFound, "not_found");
            foreach (var path in new[] { domain + "/operations", domain + "/operations/" + Guid.NewGuid() })
            {
                using var refused = await other.SendAsync(HttpMethod.Get, path);
                Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
            }
            Refused(await PostJsonAsync(platform, domain + "/plans", new { connectionId = Guid.NewGuid() }), HttpStatusCode.NotFound, "not_found");
            Refused(await PostJsonAsync(platform, apply, new { approvedChangeIds = new[] { Guid.NewGuid() } }), HttpStatusCode.BadRequest, "invalid_request");
            await ExecuteAsync("UPDATE email_dns_plans SET expires_at=clock_timestamp()-interval '1 second'");
            Refused(await PostJsonAsync(platform, apply, new { approvedChangeIds = Array.Empty<Guid>() }), HttpStatusCode.Conflict, "dns_plan_expired");
            azure.Fail(ZoneFault.ServerError);
            Refused(await PostJsonAsync(platform, domain + "/plans", new { connectionId = connection }),
                HttpStatusCode.ServiceUnavailable, "dns_provider_unavailable");
        }
        await using var off = ProvisioningHost(new() { ["EmailDns:Provisioning:Enabled"] = "false" });
        using var again = await PlatformAsync(off);
        Refused(await PostJsonAsync(again, Domains + "/" + Guid.NewGuid() + "/dns/plans", new { connectionId = Guid.NewGuid() }),
            HttpStatusCode.NotFound, "feature_disabled");
    }
}
