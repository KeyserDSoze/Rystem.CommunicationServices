using Npgsql;
using Rystem.CommunicationServices.Business.Administration;
using Rystem.CommunicationServices.Business.Mail.Dns;
using Rystem.CommunicationServices.Domains.Mail.Dns;
using Rystem.CommunicationServices.Infrastructures.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>A migrated schema with two organizations and a tenant login holding exactly the grants of
/// deploy/database/roles/rystem_tenant.sql.</summary>
public abstract class DnsPersistenceFixture : IAsyncLifetime
{
    private readonly string role = "dns_" + Guid.NewGuid().ToString("N");
    private readonly string password = Guid.NewGuid().ToString("N");
    protected readonly string schema = "test_" + Guid.NewGuid().ToString("N");
    protected readonly string connection = Environment.GetEnvironmentVariable("TEST_POSTGRES")
        ?? "Host=localhost;Port=5432;Database=rystem_test;Username=rystem;Password=rystem_test";
    protected readonly Guid tenant = Guid.NewGuid(), foreignTenant = Guid.NewGuid(), admin = Guid.NewGuid(), otherAdmin = Guid.NewGuid();
    protected readonly Guid domain = Guid.NewGuid(), foreignDomain = Guid.NewGuid();
    protected NpgsqlDataSource source = null!;
    protected TenantDatabase database = null!;
    protected MembershipActor Actor => new(tenant, admin, 0);
    protected MembershipActor Foreign => new(foreignTenant, otherAdmin, 0);
    protected static CancellationToken Ct => CancellationToken.None;

    protected const string Resource = "/subscriptions/00000000-0000-4000-8000-000000000001/resourceGroups/rg/providers/Microsoft.Network/dnsZones/";

    public virtual async Task InitializeAsync()
    {
        await using var root = new NpgsqlConnection(connection);
        await root.OpenAsync();
        await using (var setup = new NpgsqlCommand($"CREATE SCHEMA {schema}; CREATE ROLE {role} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;", root))
            await setup.ExecuteNonQueryAsync();
        var scoped = new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema };
        source = NpgsqlDataSource.Create(scoped.ConnectionString);
        await new PostgresAdministratorStore(source).MigrateAsync();
        await ExecuteAsync($"""
            INSERT INTO tenants(id,name) VALUES ('{tenant}','Tenant'),('{foreignTenant}','Other');
            INSERT INTO administrators(tenant_id,id,username,password_hash,must_change_password,version)
                VALUES ('{tenant}','{admin}','admin','unused',false,0),('{foreignTenant}','{otherAdmin}','other','unused',false,0);
            INSERT INTO email_domains(tenant_id,id,name,txt_value,claimed,verified_until)
                VALUES ('{tenant}','{domain}','mail.example.test',repeat('x',84),true,clock_timestamp()+interval '1 hour'),
                    ('{foreignTenant}','{foreignDomain}','other.test',repeat('x',84),true,clock_timestamp()+interval '1 hour');
            """);
        await ExecuteAsync(Grants("rystem_tenant", role));
        scoped.Username = role;
        scoped.Password = password;
        database = TenantDatabase.FromDedicatedSource(NpgsqlDataSource.Create(scoped.ConnectionString));
        await database.ValidateAsync();
    }

    /// <summary>A grant file of the deployment, for this schema and login.</summary>
    protected string Grants(string file, string login)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Rystem.CommunicationServices.slnx")))
                return File.ReadAllText(Path.Combine(directory.FullName, "deploy", "database", "roles", file + ".sql"))
                    .Replace("SCHEMA rystem ", $"SCHEMA {schema} ", StringComparison.Ordinal)
                    .Replace("rystem.", schema + ".", StringComparison.Ordinal)
                    .Replace("TO " + file, "TO " + login, StringComparison.Ordinal);
        throw new InvalidOperationException("Repository root not found.");
    }

    public virtual async Task DisposeAsync()
    {
        if (database is not null) await database.DisposeAsync();
        if (source is not null) await source.DisposeAsync();
        await using var root = new NpgsqlConnection(connection);
        await root.OpenAsync();
        await using var cleanup = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE; DROP ROLE IF EXISTS {role};", root);
        await cleanup.ExecuteNonQueryAsync();
    }

    protected async Task ExecuteAsync(string sql)
    {
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    protected async Task<object?> ScalarAsync(string sql)
    {
        await using var command = source.CreateCommand(sql);
        return await command.ExecuteScalarAsync();
    }

    /// <summary>A statement run with the tenant login, scoped to one organization or to none.</summary>
    protected async Task<object?> AsTenantAsync(Guid? organization, string sql)
    {
        if (organization is null)
        {
            var scoped = new NpgsqlConnectionStringBuilder(connection)
                { SearchPath = schema, Username = role, Password = password, Pooling = false };
            await using var bare = new NpgsqlConnection(scoped.ConnectionString);
            await bare.OpenAsync();
            await using var direct = new NpgsqlCommand(sql, bare);
            return await direct.ExecuteScalarAsync();
        }
        await using var scope = await database.OpenAsync(organization.Value, Ct);
        await using var command = new NpgsqlCommand(sql, scope.Connection, scope.Transaction);
        var result = await command.ExecuteScalarAsync();
        await scope.Transaction.CommitAsync();
        return result;
    }

    protected DnsConnection NewConnection(Guid organization, string zone = "example.test",
        DnsCredentialKind kind = DnsCredentialKind.ServicePrincipal) => new(organization, Guid.NewGuid(), DnsProviderKind.AzureDns,
        kind, Resource + zone, zone, [DnsRecordType.Txt, DnsRecordType.Mx],
        kind == DnsCredentialKind.ServicePrincipal ? Guid.NewGuid() : null,
        kind == DnsCredentialKind.ServicePrincipal ? Guid.NewGuid() : null,
        DnsConnectionStatus.Active, DnsProviderStatus.Success, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);
}
