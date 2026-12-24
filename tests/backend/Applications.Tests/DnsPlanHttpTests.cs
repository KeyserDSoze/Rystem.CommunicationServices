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

    private async Task<WebApplicationFactory<Program>> ServingAsync(bool withWorker = true,
        Dictionary<string, string?>? extra = null)
    {
        var changes = new Dictionary<string, string?>(extra ?? []) { ["MailPlatform:SpfInclude"] = "spf.relay.test" };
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

    [Theory]
    [InlineData("cloudflare")]
    [InlineData("route53")]
    [InlineData("google_cloud_dns")]
    public async Task The_worker_applies_a_plan_through_each_provider(string provider)
    {
        await using var role = new WorkerRole(ScopedConnection, worker);
        await using var host = await ServingAsync(extra: OtherProviders);
        using var browser = await PlatformAsync(host);
        await VerifiedAsync(browser);
        var connection = (await CreateAsync(browser, ProviderConnection(provider))).GetProperty("id").GetGuid();
        var domain = Domains + "/" + (await ReadAsync(browser, Domains + "?limit=100"))[0].GetProperty("id").GetGuid() + "/dns";
        var (status, plan) = await PostJsonAsync(browser, domain + "/plans", new { connectionId = connection });
        Assert.True(status == HttpStatusCode.Created, $"{status}: {plan}");
        Assert.Equal(["create", "create", "create"],
            plan.GetProperty("changes").EnumerateArray().Select(x => x.GetProperty("kind").GetString()));
        (status, var operation) = await PostJsonAsync(browser, domain + "/plans/" + plan.GetProperty("id").GetGuid() + "/apply",
            new { approvedChangeIds = Array.Empty<Guid>() });
        Assert.Equal(HttpStatusCode.Accepted, status);
        operation = await FinishedAsync(browser, domain + "/operations/" + operation.GetProperty("id").GetGuid());
        Assert.Equal("applied", operation.GetProperty("state").GetString());
        IZoneHarness zone = provider switch { "cloudflare" => cloudflare, "route53" => route53, _ => google };
        Assert.Equal(["v=spf1 include:spf.relay.test ~all"],
            zone.Values(new("mail." + Zone, DnsRecordType.Txt))!.Where(x => x.StartsWith("v=spf1", StringComparison.Ordinal)));
        Assert.NotNull(zone.Values(new("_dmarc.mail." + Zone, DnsRecordType.Txt)));
        Assert.DoesNotContain(FakeRoute53.SecretKey, logs.Text);
        Assert.DoesNotContain(FakeCloudflare.Token, logs.Text);
        Assert.DoesNotContain(FakeGoogleCloudDns.Token, logs.Text);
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

        (status, var undo) = await PostJsonAsync(browser, domain + "/operations/" + id + "/rollback", new { });
        Assert.True(status == HttpStatusCode.Created, $"{status}: {undo}");
        Assert.Equal(id, undo.GetProperty("rollbackOf").GetGuid());
        Assert.Equal(["remove", "remove", "remove"], undo.GetProperty("changes").EnumerateArray().Select(x => x.GetProperty("kind").GetString()));
        (status, var undoing) = await PostJsonAsync(browser, domain + "/plans/" + undo.GetProperty("id").GetGuid() + "/apply",
            new { approvedChangeIds = Array.Empty<Guid>() });
        Assert.Equal((HttpStatusCode.Accepted, id), (status, undoing.GetProperty("rollbackOf").GetGuid()));
        var finished = await FinishedAsync(browser, domain + "/operations/" + undoing.GetProperty("id").GetGuid());
        Assert.Equal("applied", finished.GetProperty("state").GetString());
        Refused(await PostJsonAsync(browser, domain + "/operations/" + finished.GetProperty("id").GetGuid() + "/rollback", new { }),
            HttpStatusCode.Conflict, "dns_not_reversible");
        Assert.DoesNotContain(Secret, logs.Text);
        Assert.DoesNotContain(FakeAzureDns.Token, logs.Text);
    }

    [Fact]
    public async Task A_record_removed_outside_appears_with_the_records()
    {
        azure.Secret = Secret;
        await using var role = new WorkerRole(ScopedConnection, worker);
        await using var host = await ServingAsync();
        using var browser = await PlatformAsync(host);
        await VerifiedAsync(browser);
        var connection = (await CreateAsync(browser, ServicePrincipal(Secret))).GetProperty("id").GetGuid();
        var listed = (await ReadAsync(browser, Domains + "?limit=100"))[0];
        var domain = Domains + "/" + listed.GetProperty("id").GetGuid() + "/dns";
        var (_, plan) = await PostJsonAsync(browser, domain + "/plans", new { connectionId = connection });
        var (_, operation) = await PostJsonAsync(browser, domain + "/plans/" + plan.GetProperty("id").GetGuid() + "/apply",
            new { approvedChangeIds = Array.Empty<Guid>() });
        await FinishedAsync(browser, domain + "/operations/" + operation.GetProperty("id").GetGuid());
        var view = await ReadAsync(browser, domain);
        Assert.Equal(0, view.GetProperty("drift").GetProperty("records").GetArrayLength());

        var dmarc = "_dmarc." + listed.GetProperty("name").GetString();
        azure.Seed(new(dmarc, DnsRecordType.Txt), 300);
        var writes = azure.Requests.Count(x => x.Method is "PUT" or "DELETE");
        JsonElement drift = default;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            await ExecuteAsync("UPDATE email_dns_drift_checks SET next_at=clock_timestamp()");
            drift = (await ReadAsync(browser, domain)).GetProperty("drift");
            if (drift.GetProperty("records").EnumerateArray().Any(x => x.GetProperty("name").GetString() == dmarc)) break;
            await Task.Delay(100);
        }
        var finding = drift.GetProperty("records").EnumerateArray().Single(x => x.GetProperty("name").GetString() == dmarc);
        Assert.Equal(("TXT", "missing"), (finding.GetProperty("type").GetString(), finding.GetProperty("state").GetString()));
        Assert.Equal(JsonValueKind.Null, drift.GetProperty("failure").ValueKind);
        Assert.Equal(writes, azure.Requests.Count(x => x.Method is "PUT" or "DELETE"));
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
            Refused(await PostJsonAsync(other, domain + "/operations/" + Guid.NewGuid() + "/rollback", new { }), HttpStatusCode.NotFound, "not_found");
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
