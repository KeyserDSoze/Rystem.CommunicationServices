using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Rystem.CommunicationServices.Applications.Administration;
using Rystem.CommunicationServices.Applications.Email;
using Rystem.CommunicationServices.Business.Email;
using Rystem.CommunicationServices.Business.Mail;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Domains.Email;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Rystem.CommunicationServices.Infrastructures.Email;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

public sealed class EmailWorkerDefaultsTests : PostgresHostFixture
{
    private const string Retention = "EmailOutbox:RetentionEnabled";
    private const string DnsRefresh = "EmailDns:RefreshEnabled";

    [Fact]
    public async Task Combined_public_host_runs_retention_and_dns_refresh_without_flags()
    {
        await using var owner = NpgsqlDataSource.Create(ScopedConnection);
        await new PostgresAdministratorStore(owner).MigrateAsync();
        var tenant = Guid.NewGuid();
        var domain = Guid.NewGuid();
        await Execute(owner, $"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Synthetic workers');
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{tenant}','{domain}','mail.test',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            """);
        await SeedFinishedMessage(owner, tenant, domain);
        var password = Guid.NewGuid().ToString("N");
        var retention = "retention_" + Guid.NewGuid().ToString("N");
        var dns = "dns_" + Guid.NewGuid().ToString("N");
        try
        {
            foreach (var role in new[] { retention, dns })
                await Execute(owner, $"CREATE ROLE {role} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS; GRANT USAGE ON SCHEMA {schema} TO {role};");
            await Execute(owner, $"""
                GRANT EXECUTE ON FUNCTION rystem_api_key_outbox_retention() TO {retention};
                GRANT EXECUTE ON FUNCTION rystem_dns_claim(),rystem_dns_complete(uuid,uuid,uuid,bigint,integer),
                    rystem_dns_dkim_claim(),rystem_dns_dkim_complete(uuid,uuid,uuid,bigint,bigint,integer), rystem_dns_readiness_claim(), rystem_dns_readiness_complete(uuid,uuid,uuid,text[]) TO {dns};
                """);
            string ConnectionFor(string role) => new NpgsqlConnectionStringBuilder(ScopedConnection) { Username = role, Password = password, Pooling = false }.ConnectionString;
            var log = new Log();
            await using var services = Services(log, new()
            {
                ["EmailPublicApi:Enabled"] = "true",
                ["ConnectionStrings:PostgresOutboxRetention"] = ConnectionFor(retention),
                ["ConnectionStrings:PostgresDnsWorker"] = ConnectionFor(dns)
            });
            var workers = Workers(services, log);
            foreach (var worker in workers) await worker.StartAsync(CancellationToken.None);
            try
            {
                await Eventually(owner, "SELECT bool_and(payload_purged_at IS NOT NULL) FROM email_outbox");
                await Eventually(owner, $"SELECT verified_until>clock_timestamp()+interval '23 hours' FROM email_domains WHERE id='{domain}'");
            }
            finally
            {
                foreach (var worker in workers) await worker.StopAsync(CancellationToken.None);
            }
            Assert.Empty(log.Warnings);
        }
        finally
        {
            foreach (var role in new[] { retention, dns })
                await Execute(owner, $"DROP OWNED BY {role}; DROP ROLE {role}");
        }
    }

    [Fact]
    public async Task Dns_refresh_checks_the_sender_domains_of_organizations_allowed_to_deliver_directly()
    {
        await using var owner = NpgsqlDataSource.Create(ScopedConnection);
        await new PostgresAdministratorStore(owner).MigrateAsync();
        var tenant = Guid.NewGuid();
        var domain = Guid.NewGuid();
        await Execute(owner, $"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Synthetic direct');
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{tenant}','{domain}','mail.test',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            UPDATE email_direct_settings SET enabled=true,bounce_host='mx.platform.test',spf_include='spf.platform.test';
            INSERT INTO email_transport_policies(tenant_id,allow_platform_relay,allow_tenant_relay,allow_direct,revision)
                VALUES ('{tenant}',true,true,true,1);
            """);
        var password = Guid.NewGuid().ToString("N");
        var dns = "dns_" + Guid.NewGuid().ToString("N");
        try
        {
            await Execute(owner, $"""
                CREATE ROLE {dns} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
                GRANT USAGE ON SCHEMA {schema} TO {dns};
                GRANT EXECUTE ON FUNCTION rystem_dns_claim(),rystem_dns_complete(uuid,uuid,uuid,bigint,integer),
                    rystem_dns_dkim_claim(),rystem_dns_dkim_complete(uuid,uuid,uuid,bigint,bigint,integer), rystem_dns_readiness_claim(), rystem_dns_readiness_complete(uuid,uuid,uuid,text[]) TO {dns};
                """);
            var log = new Log();
            await using var services = Services(log, new()
            {
                ["EmailPublicApi:Enabled"] = "true",
                ["ConnectionStrings:PostgresDnsWorker"] = new NpgsqlConnectionStringBuilder(ScopedConnection)
                    { Username = dns, Password = password, Pooling = false }.ConnectionString
            });
            var worker = Workers(services, log)[1];
            await worker.StartAsync(CancellationToken.None);
            try
            {
                // The scripted resolver has no record: the domain is checked and reported as lacking all three.
                await Eventually(owner, $"SELECT EXISTS (SELECT 1 FROM email_sender_readiness WHERE domain_id='{domain}' AND checked_at IS NOT NULL AND missing=ARRAY['return_mx','spf','dmarc'])");
            }
            finally { await worker.StopAsync(CancellationToken.None); }
            Assert.Empty(log.Warnings);
        }
        finally { await Execute(owner, $"DROP OWNED BY {dns}; DROP ROLE {dns}"); }
    }

    [Theory]
    [InlineData(Retention, "ConnectionStrings:PostgresOutboxRetention")]
    [InlineData(DnsRefresh, "ConnectionStrings:PostgresDnsWorker")]
    public async Task Default_worker_with_a_missing_connection_stops_startup_by_name(string flag, string setting)
    {
        var log = new Log();
        await using var services = Services(log, new() { ["EmailPublicApi:Enabled"] = "true" });
        var worker = Workers(services, log)[flag == Retention ? 0 : 1];

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.StartAsync(CancellationToken.None));

        Assert.Contains(setting, error.Message);
        Assert.Contains(flag, error.Message);
    }

    [Fact]
    public async Task Default_dns_refresh_without_a_trusted_resolver_stops_startup_by_name()
    {
        var log = new Log();
        await using var services = Services(log, new()
        {
            ["EmailPublicApi:Enabled"] = "true",
            ["ConnectionStrings:PostgresDnsWorker"] = ScopedConnection
        }, _ => DnsResolverConfiguration.Create(null, 53, false, allowSystemResolver: false));
        await new PostgresAdministratorStore(services.GetRequiredService<NpgsqlDataSource>()).MigrateAsync();
        var role = "dns_" + Guid.NewGuid().ToString("N");
        var password = Guid.NewGuid().ToString("N");
        var owner = services.GetRequiredService<NpgsqlDataSource>();
        try
        {
            await Execute(owner, $"""
                CREATE ROLE {role} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
                GRANT USAGE ON SCHEMA {schema} TO {role};
                GRANT EXECUTE ON FUNCTION rystem_dns_claim(),rystem_dns_complete(uuid,uuid,uuid,bigint,integer),
                    rystem_dns_dkim_claim(),rystem_dns_dkim_complete(uuid,uuid,uuid,bigint,bigint,integer), rystem_dns_readiness_claim(), rystem_dns_readiness_complete(uuid,uuid,uuid,text[]) TO {role};
                """);
            services.GetRequiredService<IConfiguration>()["ConnectionStrings:PostgresDnsWorker"] =
                new NpgsqlConnectionStringBuilder(ScopedConnection) { Username = role, Password = password, Pooling = false }.ConnectionString;

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Workers(services, log)[1].StartAsync(CancellationToken.None));

            Assert.Contains("EmailDns:ResolverAddress", error.Message);
        }
        finally
        {
            await Execute(owner, $"DROP OWNED BY {role}; DROP ROLE {role}");
        }
    }

    [Fact]
    public async Task Explicit_opt_out_on_a_combined_public_host_is_logged()
    {
        var log = new Log();
        await using var services = Services(log, new()
        {
            ["EmailPublicApi:Enabled"] = "true", [Retention] = "false", [DnsRefresh] = "false"
        });

        foreach (var worker in Workers(services, log)) await worker.StartAsync(CancellationToken.None);

        Assert.Equal(2, log.Warnings.Count);
        Assert.Contains(log.Warnings, x => x.Contains(Retention, StringComparison.Ordinal));
        Assert.Contains(log.Warnings, x => x.Contains(DnsRefresh, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, "false")]
    [InlineData("Administration", "true")]
    [InlineData("EmailApi", "true")]
    [InlineData("Dispatch", "true")]
    [InlineData("DnsRefresh", "true")]
    [InlineData("Retention", "true")]
    public async Task Split_profiles_and_hosts_without_the_public_api_keep_workers_off(string? profile, string publicApi)
    {
        var log = new Log();
        await using var services = Services(log, new() { ["HostRuntime:Profile"] = profile, ["EmailPublicApi:Enabled"] = publicApi });

        foreach (var worker in Workers(services, log)) await worker.StartAsync(CancellationToken.None);

        Assert.Empty(log.Warnings);
    }

    [Theory]
    [InlineData(null, "true", null, null, true)]
    [InlineData("Combined", "true", null, null, true)]
    [InlineData(null, "true", null, "false", false)]
    [InlineData(null, "false", null, null, false)]
    [InlineData("DnsRefresh", "false", null, null, false)]
    public void Dkim_publication_refresh_follows_the_dns_default(string? profile, string publicApi, string? dkim, string? refresh, bool expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["HostRuntime:Profile"] = profile, ["EmailPublicApi:Enabled"] = publicApi,
            ["EmailDkim:Enabled"] = dkim, ["EmailDns:RefreshDkim"] = refresh
        }).Build();

        Assert.Equal(expected, DnsRefreshHostedService.RefreshDkimPublication(configuration));
    }

    private ServiceProvider Services(Log log, Dictionary<string, string?> values, Func<IServiceProvider, IDomainDns>? dns = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(_ => NpgsqlDataSource.Create(ScopedConnection));
        services.AddSingleton(sp => new TenantDatabase(sp.GetRequiredService<NpgsqlDataSource>(), null));
        services.AddSingleton<WorkerTelemetry>();
        services.AddSingleton(sp => new PostgresOutboxRetentionStore(DatabaseSources.Create(sp, "PostgresOutboxRetention")));
        services.AddSingleton(sp => new PostgresDnsRefreshStore(DatabaseSources.Create(sp, "PostgresDnsWorker")));
        services.AddSingleton(dns ?? (_ => new Proof()));
        services.AddSingleton(new DomainAdmissionPolicy(allowTestDomains: true));
        services.AddSingleton(new SenderReadinessService(new NothingPublished()));
        return services.BuildServiceProvider();
    }

    private static BackgroundService[] Workers(IServiceProvider services, Log log)
    {
        var configuration = services.GetRequiredService<IConfiguration>();
        return
        [
            new OutboxRetentionHostedService(configuration, services, log.For<OutboxRetentionHostedService>()),
            new DnsRefreshHostedService(configuration, services, log.For<DnsRefreshHostedService>())
        ];
    }

    private async Task SeedFinishedMessage(NpgsqlDataSource owner, Guid tenant, Guid domain)
    {
        var admin = Guid.NewGuid();
        var sender = Guid.NewGuid();
        await Execute(owner, $"""
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
                VALUES ('{tenant}','{admin}','workers','unused',false,0);
            INSERT INTO email_senders(tenant_id,id,domain_id,address) VALUES ('{tenant}','{sender}','{domain}','sender@mail.test');
            """);
        await using var scoped = new TenantDatabase(owner, null);
        var issued = await new PostgresApiKeyStore(scoped, new DomainAdmissionPolicy(allowTestDomains: true)).IssueAsync(
            new(tenant, admin, 0), "Workers", 30, [new("email.send", Domains.GrantTarget.Sender, sender)], CancellationToken.None);
        await Execute(owner, $"""
            INSERT INTO email_outbox(tenant_id,id,key_id,sender_id,domain_id,sender_address,domain_name,tenant_version,
                sender_version,domain_version,idempotency_key,fingerprint,recipients,subject,text_body,state,attempt_count,completed_at)
            VALUES ('{tenant}',gen_random_uuid(),'{issued.Key!.Id}','{sender}','{domain}','sender@mail.test','mail.test',0,0,0,
                'old',sha256(convert_to('old','UTF8')),ARRAY['first@example.org'],'Subject','Body','sent',1,
                clock_timestamp()-interval '40 days')
            """);
    }

    private static async Task Execute(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task Eventually(NpgsqlDataSource source, string condition)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            await using var command = source.CreateCommand(condition);
            if (await command.ExecuteScalarAsync() is true) return;
            await Task.Delay(100);
        }
        Assert.Fail("The worker did not reach the expected state: " + condition);
    }

    private sealed class NothingPublished : IDnsLookup
    {
        public Task<DnsLookupResult> LookupAsync(string name, DnsRecordType type, CancellationToken ct) =>
            Task.FromResult(new DnsLookupResult(DnsLookupStatus.NxDomain, [], name, false));
    }

    private sealed class Proof : IDomainDns
    {
        public Task<IReadOnlyList<string>?> ReadTxtAsync(string name, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>?>([new string('x', 84)]);
    }

    private sealed class Log
    {
        private readonly List<string> warnings = [];
        public IReadOnlyList<string> Warnings { get { lock (warnings) return [.. warnings]; } }
        public ILogger<T> For<T>() => new Sink<T>(this);

        private sealed class Sink<T>(Log log) : ILogger<T>
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel level) => true;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
            {
                if (level >= LogLevel.Warning) lock (log.warnings) log.warnings.Add(format(state, error));
            }
        }
    }
}
