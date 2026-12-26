using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rystem.CommunicationServices.Applications.Administration;
using Xunit;

namespace Rystem.CommunicationServices.Applications.Tests;

/// <summary>What one replica may hold open in PostgreSQL, so that scaling out cannot use up the server.</summary>
public sealed class DatabasePoolTests
{
    private const string Plain = "Host=localhost;Database=synthetic;Username=synthetic";

    private static int Size(params (string Key, string Value)[] settings)
    {
        var values = new Dictionary<string, string?> { ["ConnectionStrings:PostgresOutboxWorker"] = Plain };
        foreach (var (key, value) in settings) values[key] = value;
        using var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build())
            .BuildServiceProvider();
        using var source = DatabaseSources.Create(services, "PostgresOutboxWorker");
        return new NpgsqlConnectionStringBuilder(source.ConnectionString).MaxPoolSize;
    }

    [Fact]
    public void A_pool_is_small_unless_configured() => Assert.Equal(10, Size());

    [Fact]
    public void The_default_size_is_a_setting() => Assert.Equal(7, Size(("DatabasePools:DefaultMaximumSize", "7")));

    [Fact]
    public void The_connection_string_states_the_size_of_its_capability() => Assert.Equal(4,
        Size(("ConnectionStrings:PostgresOutboxWorker", Plain + ";Maximum Pool Size=4"),
            ("DatabasePools:DefaultMaximumSize", "7")));

    [Fact]
    public void A_capability_setting_wins() => Assert.Equal(3,
        Size(("ConnectionStrings:PostgresOutboxWorker", Plain + ";Maximum Pool Size=4"),
            ("DatabasePools:Capabilities:PostgresOutboxWorker", "3")));

    [Theory]
    [InlineData("DatabasePools:DefaultMaximumSize", "0")]
    [InlineData("DatabasePools:DefaultMaximumSize", "201")]
    [InlineData("DatabasePools:DefaultMaximumSize", "many")]
    [InlineData("DatabasePools:Capabilities:PostgresOutboxWorker", "0")]
    [InlineData("DatabasePools:Capabilities:PostgresOutboxWorker", "")]
    public void A_wrong_size_stops_the_process(string key, string value) =>
        Assert.Throws<InvalidOperationException>(() => Size((key, value)));
}
