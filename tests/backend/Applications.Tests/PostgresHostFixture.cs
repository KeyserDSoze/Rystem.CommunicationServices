using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Rystem.CommunicationServices.Tests;

/// <summary>A Testing host over a disposable PostgreSQL schema, shared by the HTTP test classes.</summary>
public abstract class PostgresHostFixture : IAsyncLifetime
{
    protected const string Initial = "test-initial-secret-123456";
    protected const string Replacement = "replacement-password-123";
    protected readonly string schema = "test_" + Guid.NewGuid().ToString("N");
    protected readonly string connection = Environment.GetEnvironmentVariable("TEST_POSTGRES")
        ?? "Host=localhost;Port=5432;Database=rystem_test;Username=rystem;Password=rystem_test";
    protected WebApplicationFactory<Program> factory = null!;
    protected string ScopedConnection => new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString;

    public async Task InitializeAsync()
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand($"CREATE SCHEMA {schema}", db);
        await command.ExecuteNonQueryAsync();
        factory = MakeFactory(Initial);
    }

    protected WebApplicationFactory<Program> MakeFactory(string? secret) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = ScopedConnection,
                ["Administration:InitialPassword"] = secret,
                ["Administration:AllowDevelopmentDefaults"] = "false",
                ["Administration:RequireMfa"] = "false"
            }));
        });

    public async Task DisposeAsync()
    {
        if (factory is not null) await factory.DisposeAsync();
        // Every schema has its own pool; idle ones would use up the server's connections during a full run.
        await using (var scoped = new NpgsqlConnection(ScopedConnection))
            NpgsqlConnection.ClearPool(scoped);
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE", db);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>A host that requires the second factor, with a test clock and browsers at named addresses.</summary>
    private protected WebApplicationFactory<Program> MfaHost(TestClock clock) =>
        MakeFactory(Initial).WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                // The default is true; the fixture switches it off for suites about other things.
                ["Administration:RequireMfa"] = null
            }));
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton<IStartupFilter, PeerFilter>();
            });
        });

    protected HttpClient Client(WebApplicationFactory<Program>? host = null) =>
        (host ?? factory).CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false
        });

    protected static async Task<string> Csrf(HttpClient client)
    {
        using var response = await client.GetAsync("/api/admin/auth/csrf");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore == true);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("token").GetString()!;
    }

    protected static async Task<HttpResponseMessage> Post(HttpClient client, string path, object payload, string? csrf)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/admin/auth/" + path)
        { Content = JsonContent.Create(payload) };
        if (csrf is not null) request.Headers.Add("X-CSRF-TOKEN", csrf);
        return await client.SendAsync(request);
    }

    protected static async Task<HttpResponseMessage> Login(HttpClient client, string password, string username = "admin") =>
        await Post(client, "login", new { username, password }, await Csrf(client));

    // Builds an earlier database from the shipped migrations, as a deployment before an upgrade.
    protected async Task BuildSchemaAsync(NpgsqlConnection db,int upTo)
    {
        async Task Execute(string sql)
        {
            await using var cmd=new NpgsqlCommand(sql,db);
            await cmd.ExecuteNonQueryAsync();
        }
        await Execute("CREATE TABLE rystem_schema_migrations (version integer PRIMARY KEY, applied_at timestamptz NOT NULL DEFAULT now())");
        var assembly=typeof(Rystem.CommunicationServices.Infrastructures.Administration.PostgresAdministratorStore).Assembly;
        for(var version=1;version<=upTo;version++)
        {
            var sql=(string)assembly.GetType($"Rystem.CommunicationServices.Infrastructures.Administration.AdministrationMigration{version:000}",true)!
                .GetField("Sql",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;
            // Versions 64 and 73 are two scripts applied as one.
            var second=version switch{64=>"064Submission",73=>"073LateUsage",_=>null};
            if(second is not null) sql+=(string)assembly.GetType($"Rystem.CommunicationServices.Infrastructures.Administration.AdministrationMigration{second}",true)!
                .GetField("Sql",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;
            await Execute(sql.Replace("__SCHEMA__",schema,StringComparison.Ordinal));
            await Execute($"INSERT INTO rystem_schema_migrations(version) VALUES ({version})");
        }
    }
}
